use std::{
    collections::VecDeque,
    io::{Read, Write},
    net::{TcpListener, TcpStream},
    sync::{
        Arc,
        atomic::{AtomicBool, Ordering},
        mpsc::Sender,
    },
    thread::{self, JoinHandle},
    time::Duration,
};

use serde_json::Value;
use tungstenite::{Message, accept, error::Error as WebSocketError, protocol::WebSocket};

use super::response::{error_response, handle_client_text, snapshot_json};
use crate::{commands::UiCommand, worker::SharedAppState};

const HANDSHAKE_IO_TIMEOUT: Duration = Duration::from_secs(2);
const MAX_HTTP_REQUEST_BYTES: usize = 8192;

pub(super) fn spawn_api_thread(
    bind_address: String,
    state: Arc<SharedAppState>,
    command_tx: Sender<UiCommand>,
    running: Arc<AtomicBool>,
) -> Option<JoinHandle<()>> {
    match thread::Builder::new()
        .name("ruler-app-api".to_string())
        .spawn(move || run_api_server(bind_address, state, command_tx, running))
    {
        Ok(handle) => Some(handle),
        Err(error) => {
            log::error!("failed to start local API thread: {error}");
            None
        }
    }
}

fn run_api_server(
    bind_address: String,
    state: Arc<SharedAppState>,
    command_tx: Sender<UiCommand>,
    running: Arc<AtomicBool>,
) {
    let listener = match TcpListener::bind(&bind_address) {
        Ok(listener) => listener,
        Err(error) => {
            log::error!("failed to bind local API listener on {bind_address}: {error}");
            return;
        }
    };

    if let Err(error) = listener.set_nonblocking(true) {
        log::error!("failed to set local API listener nonblocking mode: {error}");
        return;
    }

    log::info!("local API runtime listening on ws://{bind_address}/ with HTTP snapshot fallback");

    let mut websocket_clients = Vec::new();
    let mut recent_payloads = VecDeque::with_capacity(2);

    while running.load(Ordering::Relaxed) {
        match listener.accept() {
            Ok((mut stream, peer_addr)) => {
                if let Err(error) = stream.set_nonblocking(false) {
                    log::debug!("failed to configure local API client {peer_addr}: {error}");
                    continue;
                }
                if let Err(error) = stream.set_read_timeout(Some(HANDSHAKE_IO_TIMEOUT)) {
                    log::debug!("failed to set local API read timeout {peer_addr}: {error}");
                    continue;
                }
                if let Err(error) = stream.set_write_timeout(Some(HANDSHAKE_IO_TIMEOUT)) {
                    log::debug!("failed to set local API write timeout {peer_addr}: {error}");
                    continue;
                }

                match classify_connection(&mut stream) {
                    Ok(ConnectionKind::WebSocket) => match accept(stream) {
                        Ok(mut websocket) => {
                            if let Err(error) = websocket.get_mut().set_nonblocking(true) {
                                log::debug!(
                                    "failed to set websocket client {peer_addr} nonblocking mode: {error}"
                                );
                                continue;
                            }

                            let payload = snapshot_json(&state);
                            if let Err(error) = websocket.send(Message::Text(payload.clone())) {
                                log::debug!(
                                    "failed to send initial websocket snapshot to {peer_addr}: {error}"
                                );
                                continue;
                            }

                            websocket_clients.push(websocket);
                            remember_payload(&mut recent_payloads, payload);
                            log::debug!("accepted websocket API client {peer_addr}");
                        }
                        Err(error) => {
                            log::debug!("failed websocket handshake for {peer_addr}: {error}");
                        }
                    },
                    Ok(ConnectionKind::HttpSnapshot) => {
                        if let Err(error) = respond_with_snapshot(&mut stream, &state) {
                            log::debug!(
                                "failed to respond to local HTTP API client {peer_addr}: {error}"
                            );
                        }
                    }
                    Err(error) => {
                        log::debug!("failed to classify local API client {peer_addr}: {error}");
                    }
                }
            }
            Err(error) if error.kind() == std::io::ErrorKind::WouldBlock => {}
            Err(error) => {
                log::error!("local API accept loop failed: {error}");
                thread::sleep(Duration::from_millis(100));
            }
        }

        process_websocket_clients(&mut websocket_clients, &state, &command_tx);
        if websocket_clients.is_empty() {
            thread::sleep(Duration::from_millis(35));
            continue;
        }

        let payload = snapshot_json(&state);
        let should_broadcast = recent_payloads.back() != Some(&payload);
        if should_broadcast {
            broadcast_snapshot(&mut websocket_clients, &payload);
            remember_payload(&mut recent_payloads, payload);
        }

        thread::sleep(Duration::from_millis(8));
    }
}

fn respond_with_snapshot(stream: &mut TcpStream, state: &SharedAppState) -> std::io::Result<()> {
    let request = read_request_head(stream)?;
    let json = snapshot_json(state).into_bytes();
    let cors_header = allowed_cors_origin(&request)
        .map(|origin| format!("Access-Control-Allow-Origin: {origin}\r\n"))
        .unwrap_or_default();
    let response = format!(
        "HTTP/1.1 200 OK\r\nContent-Type: application/json\r\nCache-Control: no-store\r\n{cors_header}Content-Length: {}\r\nConnection: close\r\n\r\n",
        json.len()
    );

    stream.write_all(response.as_bytes())?;
    stream.write_all(&json)?;
    stream.flush()?;

    Ok(())
}

/// Consume a complete, bounded HTTP request header so closing the socket
/// after the response does not trigger a TCP reset on Windows.
fn read_request_head(stream: &mut TcpStream) -> std::io::Result<String> {
    let mut data = Vec::with_capacity(1024);
    let mut chunk = [0_u8; 1024];
    loop {
        let read = stream.read(&mut chunk)?;
        if read == 0 {
            break;
        }
        let remaining = MAX_HTTP_REQUEST_BYTES.saturating_sub(data.len());
        let take = read.min(remaining);
        data.extend_from_slice(&chunk[..take]);
        if data.windows(4).any(|window| window == b"\r\n\r\n")
            || data.windows(2).any(|window| window == b"\n\n")
        {
            break;
        }
        if take < read || data.len() >= MAX_HTTP_REQUEST_BYTES {
            return Err(std::io::Error::new(
                std::io::ErrorKind::InvalidData,
                "HTTP request header too large",
            ));
        }
    }
    Ok(String::from_utf8_lossy(&data).into_owned())
}

fn allowed_cors_origin(request: &str) -> Option<&str> {
    let origin = request.lines().find_map(|line| {
        let (name, value) = line.split_once(':')?;
        name.trim()
            .eq_ignore_ascii_case("origin")
            .then(|| value.trim())
    })?;
    is_local_origin(origin).then_some(origin)
}

fn is_local_origin(origin: &str) -> bool {
    let Some(rest) = origin
        .strip_prefix("http://")
        .or_else(|| origin.strip_prefix("https://"))
    else {
        return false;
    };
    if rest.is_empty() || rest.contains('/') || rest.contains('@') {
        return false;
    }
    if let Some(bracketed) = rest.strip_prefix('[') {
        let Some((host, remainder)) = bracketed.split_once(']') else {
            return false;
        };
        if !host.eq_ignore_ascii_case("::1") {
            return false;
        }
        return remainder.is_empty() || remainder.strip_prefix(':').is_some_and(is_valid_port);
    }
    let (host, port) = match rest.split_once(':') {
        Some((host, port)) => (host, Some(port)),
        None => (rest, None),
    };
    if host.eq_ignore_ascii_case("localhost") || host == "127.0.0.1" {
        port.map_or(true, is_valid_port)
    } else {
        false
    }
}

fn is_valid_port(port: &str) -> bool {
    !port.is_empty() && port.bytes().all(|byte| byte.is_ascii_digit())
}

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
enum ConnectionKind {
    WebSocket,
    HttpSnapshot,
}

fn classify_connection(stream: &mut TcpStream) -> std::io::Result<ConnectionKind> {
    let mut buffer = [0_u8; 2048];
    let bytes_read = stream.peek(&mut buffer)?;
    let request = String::from_utf8_lossy(&buffer[..bytes_read]);
    if request
        .lines()
        .any(|line| line.eq_ignore_ascii_case("Upgrade: websocket"))
    {
        if !websocket_origin_allowed(&request) {
            return Err(std::io::Error::new(
                std::io::ErrorKind::PermissionDenied,
                "websocket origin is not allowed",
            ));
        }
        Ok(ConnectionKind::WebSocket)
    } else {
        Ok(ConnectionKind::HttpSnapshot)
    }
}

fn websocket_origin_allowed(request: &str) -> bool {
    let origin = request.lines().find_map(|line| {
        let (name, value) = line.split_once(':')?;
        name.trim()
            .eq_ignore_ascii_case("origin")
            .then(|| value.trim())
    });
    origin.is_none_or(|value| value.eq_ignore_ascii_case("null") || is_local_origin(value))
}

fn process_websocket_clients(
    clients: &mut Vec<WebSocket<TcpStream>>,
    state: &SharedAppState,
    command_tx: &Sender<UiCommand>,
) {
    clients.retain_mut(|client| drain_client_messages(client, state, command_tx));
}

fn drain_client_messages(
    client: &mut WebSocket<TcpStream>,
    state: &SharedAppState,
    command_tx: &Sender<UiCommand>,
) -> bool {
    loop {
        match client.read() {
            Ok(Message::Text(text)) => {
                let response = handle_client_text(state, command_tx, text.as_str());
                if send_response(client, &response).is_err() {
                    return false;
                }
            }
            Ok(Message::Binary(_)) => {
                let response = error_response(
                    None,
                    "invalid_message",
                    "websocket requests must be UTF-8 JSON text".to_string(),
                );
                if send_response(client, &response).is_err() {
                    return false;
                }
            }
            Ok(Message::Close(_)) => return false,
            Ok(Message::Ping(bytes)) => {
                if client.send(Message::Pong(bytes)).is_err() {
                    return false;
                }
            }
            Ok(_) => {}
            Err(WebSocketError::Io(error)) if error.kind() == std::io::ErrorKind::WouldBlock => {
                return true;
            }
            Err(WebSocketError::AlreadyClosed) | Err(WebSocketError::ConnectionClosed) => {
                return false;
            }
            Err(error) => {
                log::debug!("dropping websocket API client after read failure: {error}");
                return false;
            }
        }
    }
}

fn send_response(client: &mut WebSocket<TcpStream>, response: &Value) -> tungstenite::Result<()> {
    client.send(Message::Text(response.to_string().into()))
}

fn broadcast_snapshot(clients: &mut Vec<WebSocket<TcpStream>>, payload: &str) {
    clients.retain_mut(
        |client| match client.send(Message::Text(payload.to_string().into())) {
            Ok(()) => true,
            Err(WebSocketError::Io(error)) if error.kind() == std::io::ErrorKind::WouldBlock => {
                true
            }
            Err(error) => {
                log::debug!("dropping websocket API client after send failure: {error}");
                false
            }
        },
    );
}

fn remember_payload(recent_payloads: &mut VecDeque<String>, payload: String) {
    if recent_payloads.len() == recent_payloads.capacity() {
        recent_payloads.pop_front();
    }
    recent_payloads.push_back(payload);
}

#[cfg(test)]
mod tests {
    use super::{
        allowed_cors_origin, respond_with_snapshot, websocket_origin_allowed,
    };
    use crate::worker::SharedAppState;
    use std::{
        io::{Read, Write},
        net::{TcpListener, TcpStream},
        sync::Arc,
        thread,
        time::Duration,
    };

    #[test]
    fn http_snapshot_consumes_request_and_closes_cleanly_on_loopback() {
        let listener = TcpListener::bind("127.0.0.1:0").expect("bind loopback test port");
        let address = listener.local_addr().expect("local addr");
        let state = Arc::new(SharedAppState::default());
        let server = thread::spawn(move || {
            let (mut stream, _) = listener.accept().expect("accept loopback client");
            stream
                .set_read_timeout(Some(Duration::from_secs(2)))
                .expect("read timeout");
            stream
                .set_write_timeout(Some(Duration::from_secs(2)))
                .expect("write timeout");
            respond_with_snapshot(&mut stream, &state).expect("respond with snapshot");
        });

        let mut client = TcpStream::connect(address).expect("connect loopback");
        client
            .set_read_timeout(Some(Duration::from_secs(5)))
            .expect("client read timeout");
        client
            .write_all(
                b"GET / HTTP/1.1\r\nHost: 127.0.0.1\r\nOrigin: http://localhost:3000\r\n\r\n",
            )
            .expect("write request");
        client.flush().expect("flush request");

        let mut response = Vec::new();
        client
            .read_to_end(&mut response)
            .expect("response should end with clean EOF, not reset");
        server.join().expect("server thread");

        let text = String::from_utf8(response).expect("utf8 response");
        assert!(text.starts_with("HTTP/1.1 200 OK\r\n"));
        assert!(text.contains("Access-Control-Allow-Origin: http://localhost:3000\r\n"));
        assert!(text.contains("Connection: close\r\n"));
        let (head, body) = text.split_once("\r\n\r\n").expect("header separator");
        let content_length: usize = head
            .lines()
            .find_map(|line| line.strip_prefix("Content-Length: "))
            .expect("content length")
            .parse()
            .expect("numeric content length");
        assert_eq!(body.len(), content_length);
        let value: serde_json::Value = serde_json::from_str(body).expect("json body");
        assert_eq!(value["apiVersion"], 2);
    }

    #[test]
    fn cors_only_reflects_loopback_origins() {
        assert_eq!(
            allowed_cors_origin("GET / HTTP/1.1\r\nOrigin: http://localhost:3000\r\n"),
            Some("http://localhost:3000")
        );
        assert_eq!(
            allowed_cors_origin("GET / HTTP/1.1\r\nOrigin: http://127.0.0.1:5173\r\n"),
            Some("http://127.0.0.1:5173")
        );
        assert_eq!(
            allowed_cors_origin("GET / HTTP/1.1\r\nOrigin: https://[::1]:8080\r\n"),
            Some("https://[::1]:8080")
        );
        assert_eq!(
            allowed_cors_origin("GET / HTTP/1.1\r\nOrigin: https://evil.example\r\n"),
            None
        );
        assert_eq!(
            allowed_cors_origin("GET / HTTP/1.1\r\nOrigin: http://localhost.evil.example\r\n"),
            None
        );
        assert_eq!(
            allowed_cors_origin("GET / HTTP/1.1\r\nOrigin: null\r\n"),
            None
        );
        assert_eq!(allowed_cors_origin("GET / HTTP/1.1\r\n"), None);
    }

    #[test]
    fn websocket_origin_allows_obs_local_file_and_loopback_only() {
        assert!(websocket_origin_allowed(
            "GET / HTTP/1.1\r\nUpgrade: websocket\r\n"
        ));
        assert!(websocket_origin_allowed(
            "GET / HTTP/1.1\r\nUpgrade: websocket\r\nOrigin: null\r\n"
        ));
        assert!(websocket_origin_allowed(
            "GET / HTTP/1.1\r\nUpgrade: websocket\r\nOrigin: http://localhost:3000\r\n"
        ));
        assert!(!websocket_origin_allowed(
            "GET / HTTP/1.1\r\nUpgrade: websocket\r\nOrigin: https://evil.example\r\n"
        ));
    }
}
