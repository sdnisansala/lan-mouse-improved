use crate::client::ClientManager;
use crate::clipboard::{ClipboardAssembler, clipboard_events};
use lan_mouse_ipc::{ClientHandle, DEFAULT_PORT};
use lan_mouse_proto::{CAPABILITY_CLIPBOARD_TEXT, MAX_CLIPBOARD_SIZE, MAX_EVENT_SIZE, ProtoEvent};
use local_channel::mpsc::{Receiver, Sender, channel};
use std::{
    cell::RefCell,
    collections::{HashMap, HashSet},
    io,
    net::SocketAddr,
    rc::Rc,
    sync::Arc,
    time::Duration,
};
use thiserror::Error;
use tokio::{
    net::UdpSocket,
    sync::{Mutex, mpsc::UnboundedSender},
    task::{JoinSet, spawn_local},
};
use webrtc_dtls::{
    config::{Config, ExtendedMasterSecretType},
    conn::DTLSConn,
    crypto::Certificate,
};
use webrtc_util::Conn;

#[derive(Debug, Error)]
pub(crate) enum LanMouseConnectionError {
    #[error(transparent)]
    Bind(#[from] io::Error),
    #[error(transparent)]
    Dtls(#[from] webrtc_dtls::Error),
    #[error(transparent)]
    Webrtc(#[from] webrtc_util::Error),
    #[error("not connected")]
    NotConnected,
    #[error("emulation is disabled on the target device")]
    TargetEmulationDisabled,
    #[error("Connection timed out")]
    Timeout,
}

const DEFAULT_CONNECTION_TIMEOUT: Duration = Duration::from_secs(5);

async fn connect(
    addr: SocketAddr,
    cert: Certificate,
) -> Result<(Arc<dyn Conn + Sync + Send>, SocketAddr), (SocketAddr, LanMouseConnectionError)> {
    log::info!("connecting to {addr} ...");
    let conn = Arc::new(
        UdpSocket::bind("0.0.0.0:0")
            .await
            .map_err(|e| (addr, e.into()))?,
    );
    conn.connect(addr).await.map_err(|e| (addr, e.into()))?;
    let config = Config {
        certificates: vec![cert],
        server_name: "ignored".to_owned(),
        insecure_skip_verify: true,
        extended_master_secret: ExtendedMasterSecretType::Require,
        ..Default::default()
    };
    let timeout = tokio::time::sleep(DEFAULT_CONNECTION_TIMEOUT);
    tokio::select! {
        _ = timeout => Err((addr, LanMouseConnectionError::Timeout)),
        result = DTLSConn::new(conn, config, true, None) => match result {
            Ok(dtls_conn) => Ok((Arc::new(dtls_conn), addr)),
            Err(e) => Err((addr, e.into())),
        }
    }
}

async fn connect_any(
    addrs: &[SocketAddr],
    cert: Certificate,
) -> Result<(Arc<dyn Conn + Send + Sync>, SocketAddr), LanMouseConnectionError> {
    let mut joinset = JoinSet::new();
    for &addr in addrs {
        joinset.spawn_local(connect(addr, cert.clone()));
    }
    loop {
        match joinset.join_next().await {
            None => return Err(LanMouseConnectionError::NotConnected),
            Some(r) => match r.expect("join error") {
                Ok(conn) => return Ok(conn),
                Err((a, e)) => {
                    log::warn!("failed to connect to {a}: `{e}`")
                }
            },
        };
    }
}

pub(crate) struct LanMouseConnection {
    cert: Certificate,
    client_manager: ClientManager,
    conns: Rc<Mutex<HashMap<SocketAddr, Arc<dyn Conn + Send + Sync>>>>,
    connecting: Rc<Mutex<HashSet<ClientHandle>>>,
    recv_rx: Receiver<(ClientHandle, ProtoEvent)>,
    recv_tx: Sender<(ClientHandle, ProtoEvent)>,
    ping_response: Rc<RefCell<HashSet<SocketAddr>>>,
    state_changed_tx: UnboundedSender<ClientHandle>,
    clipboard_tx: UnboundedSender<String>,
    peer_capabilities: Rc<RefCell<HashMap<ClientHandle, u32>>>,
    pending_clipboards: Rc<RefCell<HashMap<ClientHandle, String>>>,
}

struct ConnectParams {
    client_manager: ClientManager,
    cert: Certificate,
    handle: ClientHandle,
    conns: Rc<Mutex<HashMap<SocketAddr, Arc<dyn Conn + Send + Sync>>>>,
    connecting: Rc<Mutex<HashSet<ClientHandle>>>,
    tx: Sender<(ClientHandle, ProtoEvent)>,
    ping_response: Rc<RefCell<HashSet<SocketAddr>>>,
    state_changed_tx: UnboundedSender<ClientHandle>,
    peer_capabilities: Rc<RefCell<HashMap<ClientHandle, u32>>>,
    pending_clipboards: Rc<RefCell<HashMap<ClientHandle, String>>>,
    clipboard_tx: UnboundedSender<String>,
}

struct ReceiveParams {
    client_manager: ClientManager,
    handle: ClientHandle,
    addr: SocketAddr,
    conn: Arc<dyn Conn + Send + Sync>,
    conns: Rc<Mutex<HashMap<SocketAddr, Arc<dyn Conn + Send + Sync>>>>,
    tx: Sender<(ClientHandle, ProtoEvent)>,
    ping_response: Rc<RefCell<HashSet<SocketAddr>>>,
    state_changed_tx: UnboundedSender<ClientHandle>,
    peer_capabilities: Rc<RefCell<HashMap<ClientHandle, u32>>>,
    pending_clipboards: Rc<RefCell<HashMap<ClientHandle, String>>>,
    clipboard_tx: UnboundedSender<String>,
}

impl LanMouseConnection {
    pub(crate) fn new(
        cert: Certificate,
        client_manager: ClientManager,
        state_changed_tx: UnboundedSender<ClientHandle>,
        clipboard_tx: UnboundedSender<String>,
    ) -> Self {
        let (recv_tx, recv_rx) = channel();
        Self {
            cert,
            client_manager,
            conns: Default::default(),
            connecting: Default::default(),
            recv_rx,
            recv_tx,
            ping_response: Default::default(),
            state_changed_tx,
            clipboard_tx,
            peer_capabilities: Default::default(),
            pending_clipboards: Default::default(),
        }
    }

    pub(crate) async fn broadcast_clipboard(&self, text: &str) {
        if text.len() > MAX_CLIPBOARD_SIZE {
            log::warn!(
                "ignoring clipboard text larger than {} bytes",
                MAX_CLIPBOARD_SIZE
            );
            return;
        }
        for handle in self.client_manager.active_clients() {
            self.send_clipboard_to_handle(handle, text.to_owned()).await;
        }
    }

    fn connect_params(&self, handle: ClientHandle) -> ConnectParams {
        ConnectParams {
            client_manager: self.client_manager.clone(),
            cert: self.cert.clone(),
            handle,
            conns: self.conns.clone(),
            connecting: self.connecting.clone(),
            tx: self.recv_tx.clone(),
            ping_response: self.ping_response.clone(),
            state_changed_tx: self.state_changed_tx.clone(),
            peer_capabilities: self.peer_capabilities.clone(),
            pending_clipboards: self.pending_clipboards.clone(),
            clipboard_tx: self.clipboard_tx.clone(),
        }
    }

    async fn send_clipboard_to_handle(&self, handle: ClientHandle, text: String) {
        let conn = if let Some(addr) = self.client_manager.active_addr(handle) {
            let conns = self.conns.lock().await;
            conns.get(&addr).cloned()
        } else {
            None
        };

        if let Some(conn) = conn {
            let capabilities = self
                .peer_capabilities
                .borrow()
                .get(&handle)
                .copied()
                .unwrap_or_default();
            if capabilities & CAPABILITY_CLIPBOARD_TEXT != 0 {
                send_clipboard_text(conn, &text).await;
            } else {
                self.pending_clipboards.borrow_mut().insert(handle, text);
            }
            return;
        }

        self.pending_clipboards.borrow_mut().insert(handle, text);
        let mut connecting = self.connecting.lock().await;
        if !connecting.contains(&handle) {
            connecting.insert(handle);
            spawn_local(connect_to_handle(self.connect_params(handle)));
        }
    }

    pub(crate) async fn recv(&mut self) -> (ClientHandle, ProtoEvent) {
        self.recv_rx.recv().await.expect("channel closed")
    }

    pub(crate) async fn send(
        &self,
        event: ProtoEvent,
        handle: ClientHandle,
    ) -> Result<(), LanMouseConnectionError> {
        let event_description = event.to_string();
        let (buf, len): ([u8; MAX_EVENT_SIZE], usize) = event.into();
        let buf = &buf[..len];
        if let Some(addr) = self.client_manager.active_addr(handle) {
            let conn = {
                let conns = self.conns.lock().await;
                conns.get(&addr).cloned()
            };
            if let Some(conn) = conn {
                if !self.client_manager.alive(handle) {
                    return Err(LanMouseConnectionError::TargetEmulationDisabled);
                }
                match conn.send(buf).await {
                    Ok(_) => {}
                    Err(e) => {
                        log::warn!("client {handle} failed to send: {e}");
                        disconnect(
                            &self.client_manager,
                            handle,
                            addr,
                            &self.conns,
                            &self.state_changed_tx,
                            &self.peer_capabilities,
                            &self.pending_clipboards,
                        )
                        .await;
                    }
                }
                log::trace!("{event_description} >->->->->- {addr}");
                return Ok(());
            }
        }

        // check if we are already trying to connect
        let mut connecting = self.connecting.lock().await;
        if !connecting.contains(&handle) {
            connecting.insert(handle);
            // connect in the background
            spawn_local(connect_to_handle(self.connect_params(handle)));
        }
        Err(LanMouseConnectionError::NotConnected)
    }
}

async fn connect_to_handle(params: ConnectParams) -> Result<(), LanMouseConnectionError> {
    let ConnectParams {
        client_manager,
        cert,
        handle,
        conns,
        connecting,
        tx,
        ping_response,
        state_changed_tx,
        peer_capabilities,
        pending_clipboards,
        clipboard_tx,
    } = params;
    log::info!("client {handle} connecting ...");
    // sending did not work, figure out active conn.
    if let Some(addrs) = client_manager.get_ips(handle) {
        let port = client_manager.get_port(handle).unwrap_or(DEFAULT_PORT);
        let addrs = addrs
            .into_iter()
            .map(|a| SocketAddr::new(a, port))
            .collect::<Vec<_>>();
        log::info!("client ({handle}) connecting ... (ips: {addrs:?})");
        let res = connect_any(&addrs, cert).await;
        let (conn, addr) = match res {
            Ok(c) => c,
            Err(e) => {
                connecting.lock().await.remove(&handle);
                return Err(e);
            }
        };
        log::info!("client ({handle}) connected @ {addr}");
        client_manager.set_active_addr(handle, Some(addr));
        conns.lock().await.insert(addr, conn.clone());
        connecting.lock().await.remove(&handle);

        // poll connection for active
        spawn_local(ping_pong(addr, conn.clone(), ping_response.clone()));

        // receiver
        spawn_local(receive_loop(ReceiveParams {
            client_manager,
            handle,
            addr,
            conn,
            conns,
            tx,
            ping_response,
            state_changed_tx,
            peer_capabilities,
            pending_clipboards,
            clipboard_tx,
        }));
        return Ok(());
    }
    connecting.lock().await.remove(&handle);
    Err(LanMouseConnectionError::NotConnected)
}

async fn ping_pong(
    addr: SocketAddr,
    conn: Arc<dyn Conn + Send + Sync>,
    ping_response: Rc<RefCell<HashSet<SocketAddr>>>,
) {
    loop {
        let (buf, len) = ProtoEvent::Ping.into();

        // send 4 pings, at least one must be answered
        for _ in 0..4 {
            if let Err(e) = conn.send(&buf[..len]).await {
                log::warn!("{addr}: send error `{e}`, closing connection");
                let _ = conn.close().await;
                break;
            }
            log::trace!("PING >->->->->- {addr}");

            tokio::time::sleep(Duration::from_millis(500)).await;
        }

        if !ping_response.borrow_mut().remove(&addr) {
            log::warn!("{addr} did not respond, closing connection");
            let _ = conn.close().await;
            return;
        }
    }
}

async fn receive_loop(params: ReceiveParams) {
    let ReceiveParams {
        client_manager,
        handle,
        addr,
        conn,
        conns,
        tx,
        ping_response,
        state_changed_tx,
        peer_capabilities,
        pending_clipboards,
        clipboard_tx,
    } = params;
    let mut buf = [0u8; MAX_EVENT_SIZE];
    let mut clipboard_assembler = ClipboardAssembler::default();
    loop {
        // Zero the unused tail because a legacy Pong carries only the
        // liveness byte; stale bytes here could look like capability bits.
        buf.fill(0);
        if conn.recv(&mut buf).await.is_err() {
            break;
        }
        match buf.try_into() {
            Ok(event) => {
                log::trace!("{addr} <==<==<== {event}");
                match event {
                    ProtoEvent::Pong {
                        alive,
                        capabilities,
                    } => {
                        client_manager.set_active_addr(handle, Some(addr));
                        let changed = client_manager.alive(handle) != alive;
                        client_manager.set_alive(handle, alive);
                        if changed {
                            let _ = state_changed_tx.send(handle);
                        }
                        peer_capabilities.borrow_mut().insert(handle, capabilities);
                        if capabilities & CAPABILITY_CLIPBOARD_TEXT != 0 {
                            let pending = { pending_clipboards.borrow_mut().remove(&handle) };
                            if let Some(text) = pending {
                                send_clipboard_text(conn.clone(), &text).await;
                            }
                        } else {
                            pending_clipboards.borrow_mut().remove(&handle);
                        }
                        ping_response.borrow_mut().insert(addr);
                    }
                    ProtoEvent::Hello { commit } => {
                        client_manager.set_peer_commit(handle, Some(commit));
                    }
                    ProtoEvent::ClipboardChunk {
                        transfer_id,
                        index,
                        count,
                        data,
                    } => {
                        if let Some(text) =
                            clipboard_assembler.push(transfer_id, index, count, data)
                        {
                            if clipboard_tx.send(text).is_err() {
                                log::debug!("clipboard receiver is no longer available");
                            }
                        }
                    }
                    event => tx.send((handle, event)).expect("channel closed"),
                }
            }
            // Skip undecodable datagrams without dropping the
            // connection. Each DTLS recv is one framed message, so
            // skipping is safe and keeps us forward-compatible with
            // peers that send event types we don't yet know about.
            Err(e) => log::debug!("ignoring undecodable event from {addr}: {e}"),
        }
    }
    log::warn!("recv error");
    disconnect(
        &client_manager,
        handle,
        addr,
        &conns,
        &state_changed_tx,
        &peer_capabilities,
        &pending_clipboards,
    )
    .await;
}

async fn disconnect(
    client_manager: &ClientManager,
    handle: ClientHandle,
    addr: SocketAddr,
    conns: &Mutex<HashMap<SocketAddr, Arc<dyn Conn + Send + Sync>>>,
    state_changed_tx: &UnboundedSender<ClientHandle>,
    peer_capabilities: &RefCell<HashMap<ClientHandle, u32>>,
    pending_clipboards: &RefCell<HashMap<ClientHandle, String>>,
) {
    log::warn!("client ({handle}) @ {addr} connection closed");
    conns.lock().await.remove(&addr);
    client_manager.set_active_addr(handle, None);
    client_manager.set_peer_commit(handle, None);
    peer_capabilities.borrow_mut().remove(&handle);
    pending_clipboards.borrow_mut().remove(&handle);
    if client_manager.alive(handle) {
        client_manager.set_alive(handle, false);
        let _ = state_changed_tx.send(handle);
    }
    let active: Vec<SocketAddr> = conns.lock().await.keys().copied().collect();
    log::info!("active connections: {active:?}");
}

async fn send_clipboard_text(conn: Arc<dyn Conn + Send + Sync>, text: &str) {
    let Some(events) = clipboard_events(text) else {
        log::warn!("clipboard text exceeds the synchronization limit");
        return;
    };
    for event in events {
        let (buf, len): ([u8; MAX_EVENT_SIZE], usize) = event.into();
        if let Err(error) = conn.send(&buf[..len]).await {
            log::warn!("failed to send clipboard text: {error}");
            break;
        }
    }
}
