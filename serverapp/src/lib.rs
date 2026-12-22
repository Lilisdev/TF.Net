//! TF.Net 1 reference server. It relays and compares opaque values and keeps lobby and match
//! bookkeeping; it never computes game state.

pub mod canonical;
pub mod config;
mod ending;
mod features;
mod handlers;
mod hub;
pub mod ids;
pub mod keys;
mod limits;
mod lobbies;
mod lobby;
mod matches;
mod proto;
mod queues;
mod ratings;
mod relay;
mod reports;
mod session;

/// Test support: the §7 agreement as the server computes it for its own bots.
pub use matches::{agreement, agreement_object};

use axum::extract::{ConnectInfo, State, WebSocketUpgrade};
use axum::http::{header, HeaderValue, StatusCode};
use axum::response::{IntoResponse, Response};
use axum::routing::get;
use axum::Router;
use config::Config;
use features::Features;
use hub::{Hub, Shared};
use serde_json::json;
use std::net::SocketAddr;
use std::sync::{Arc, Mutex};
use std::time::{Duration, Instant};

/// WebSocket path; the capabilities announce it as `ws`.
pub const WS_PATH: &str = "/tfnet/1";

/// A running server.
pub struct Running {
    pub http: SocketAddr,
    /// The bound relay socket, when the relay runs.
    pub relay_udp: Option<SocketAddr>,
    pub server_id: String,
    /// Ends when the HTTP server stopped (after `shutdown`, once open connections closed).
    pub task: tokio::task::JoinHandle<()>,
    shutdown: tokio::sync::watch::Sender<bool>,
    shared: Arc<Shared>,
}

impl Running {
    /// Stops accepting connections, closes every open one with a Close frame, ends the timers and
    /// writes pending ratings. `task` then completes.
    pub async fn shutdown(&self) {
        self.shutdown.send_replace(true);
        let links: Vec<hub::Link> = self.shared.lock().sessions.values_mut().filter_map(|s| s.link.take()).collect();
        for link in &links {
            link.close();
        }
        flush_ratings(&self.shared).await;
    }
}

/// Binds every socket, then serves in the background.
pub async fn start(cfg: Config) -> Result<Running, String> {
    if cfg.public_ws.is_none() {
        tracing::warn!(ws = %cfg.public_ws(), "no --public-ws: announcing a wss:// URL on the listen address, for local tests only");
    }
    std::fs::create_dir_all(&cfg.data_dir).map_err(|e| format!("data dir {}: {e}", cfg.data_dir.display()))?;
    let key = keys::load_or_create(&cfg.key_path())?;
    let listener = tokio::net::TcpListener::bind(cfg.listen).await.map_err(|e| format!("listen: {e}"))?;
    let http = listener.local_addr().map_err(|e| format!("listen: {e}"))?;
    let ratings = ratings::Ratings::load(cfg.data_dir.join("ratings.json"))?;
    let reports_dir = cfg.data_dir.join("reports");
    if !cfg.is_off("reports") {
        std::fs::create_dir_all(&reports_dir).map_err(|e| format!("reports dir: {e}"))?;
    }
    // A relay that fails to bind reads off (§3) instead of stopping the server.
    let relay = if cfg.is_off("relay") {
        None
    } else {
        match tokio::net::UdpSocket::bind(cfg.relay_udp).await {
            Ok(socket) => {
                let bound = socket.local_addr().map_err(|e| format!("relay: {e}"))?;
                let public = cfg.relay_public.clone().unwrap_or_else(|| bound.to_string());
                let table = Arc::new(Mutex::new(relay::RelayTable::default()));
                tokio::spawn(relay::serve(Arc::new(socket), table.clone()));
                Some((hub::RelayHandle { table, public }, bound))
            }
            Err(e) => {
                tracing::warn!(error = %e, "relay failed to start; announcing it off");
                None
            }
        }
    };
    let relay_udp = relay.as_ref().map(|(_, bound)| *bound);
    let features = Features::resolve(&cfg, relay.is_some());
    let server_id = key.server_id.clone();
    let cfg_max_connections = cfg.limits.max_connections;
    let shared = Arc::new(Shared {
        cfg: Arc::new(cfg),
        key,
        features,
        hub: Mutex::new(Hub::new(ratings)),
        connections: Arc::new(tokio::sync::Semaphore::new(cfg_max_connections)),
        relay: relay.map(|(handle, _)| handle),
        reports_dir,
    });
    tracing::info!(server_id = %shared.key.server_id, features = ?shared.features.names_on(), "server ready");

    let (shutdown, stopping) = tokio::sync::watch::channel(false);
    let ticker = shared.clone();
    until_shutdown(stopping.clone(), async move {
        let mut every = tokio::time::interval(Duration::from_millis(100));
        loop {
            every.tick().await;
            ticker.tick(Instant::now());
        }
    });
    until_shutdown(stopping.clone(), save_ratings(shared.clone()));
    if shared.features.reports {
        until_shutdown(stopping.clone(), sweep_reports(shared.clone()));
    }

    let app = router(shared.clone());
    let mut stop_http = stopping;
    let task = tokio::spawn(async move {
        let service = app.into_make_service_with_connect_info::<SocketAddr>();
        let graceful = async move { shutdown_requested(&mut stop_http).await };
        if let Err(e) = axum::serve(listener, service).with_graceful_shutdown(graceful).await {
            tracing::error!(error = %e, "http server stopped");
        }
    });
    Ok(Running { http, relay_udp, server_id, task, shutdown, shared })
}

/// Runs a background loop until the server shuts down.
fn until_shutdown(
    mut stopping: tokio::sync::watch::Receiver<bool>,
    work: impl std::future::Future<Output = ()> + Send + 'static,
) {
    tokio::spawn(async move {
        tokio::select! {
            _ = work => {}
            _ = shutdown_requested(&mut stopping) => {}
        }
    });
}

/// Completes once `Running::shutdown` was called. Dropping `Running` without it keeps the server up.
async fn shutdown_requested(stopping: &mut tokio::sync::watch::Receiver<bool>) {
    if stopping.wait_for(|s| *s).await.is_err() {
        std::future::pending::<()>().await;
    }
}

/// Reports are swept for age and total size this often, and once at startup.
const REPORTS_SWEEP_EVERY: Duration = Duration::from_secs(24 * 3600);

async fn sweep_reports(shared: Arc<Shared>) {
    let mut every = tokio::time::interval(REPORTS_SWEEP_EVERY);
    loop {
        every.tick().await;
        let dir = shared.reports_dir.clone();
        let max_age = Duration::from_secs(u64::from(shared.cfg.limits.report_days) * 24 * 3600);
        let quota = shared.cfg.limits.reports_total_bytes;
        match tokio::task::spawn_blocking(move || reports::sweep(&dir, max_age, quota)).await {
            Ok(Ok(n)) => tracing::debug!(deleted = n, "reports swept"),
            Ok(Err(e)) => tracing::warn!(error = %e, "report sweep failed"),
            Err(e) => tracing::warn!(error = %e, "report sweep failed"),
        }
    }
}

/// How often changed ratings are written; several matches ending together cost one write.
const RATINGS_SAVE_EVERY: Duration = Duration::from_millis(500);

/// Writes the ratings file when it changed: a snapshot under the hub lock, the write outside it.
async fn save_ratings(shared: Arc<Shared>) {
    let mut every = tokio::time::interval(RATINGS_SAVE_EVERY);
    loop {
        every.tick().await;
        flush_ratings(&shared).await;
    }
}

async fn flush_ratings(shared: &Shared) {
    let Some((path, file)) = shared.lock().ratings.take_snapshot() else { return };
    match tokio::task::spawn_blocking(move || ratings::write_snapshot(&path, &file)).await {
        Ok(Ok(())) => {}
        Ok(Err(e)) => tracing::warn!(error = %e, "could not save ratings"),
        Err(e) => tracing::warn!(error = %e, "ratings writer failed"),
    }
}

fn router(shared: Arc<Shared>) -> Router {
    let mut app = Router::new().route("/.well-known/tfnet", get(capabilities)).route(WS_PATH, get(websocket));
    if shared.features.reports {
        app = app.route(reports::REPORT_PATH, axum::routing::post(reports::post_report));
    }
    app.with_state(shared)
}

async fn capabilities(State(shared): State<Arc<Shared>>) -> Response {
    let cfg = &shared.cfg;
    let ws = shared.public_ws();
    let mut limits = json!({
        "frame_bytes": cfg.limits.frame_bytes,
        "messages_per_second": cfg.limits.messages_per_second,
        "local_players": cfg.limits.local_players,
        "seats": cfg.limits.seats,
    });
    if shared.features.reports {
        limits["report_bytes"] = json!(cfg.limits.report_bytes);
        limits["report_days"] = json!(cfg.limits.report_days);
    }
    let games: Vec<_> = cfg.games.iter().map(|g| json!({ "id": g.id, "versions": g.versions })).collect();
    let body = json!({
        "tfnet": hub::TFNET_VERSIONS,
        "server_id": shared.key.server_id,
        "name": cfg.name,
        "ws": ws,
        "games": games,
        "features": shared.features.to_json(),
        "limits": limits,
    });
    let mut resp = (StatusCode::OK, body.to_string()).into_response();
    let h = resp.headers_mut();
    h.insert(header::CONTENT_TYPE, HeaderValue::from_static("application/json"));
    h.insert(header::ACCESS_CONTROL_ALLOW_ORIGIN, HeaderValue::from_static("*"));
    h.insert(header::CACHE_CONTROL, HeaderValue::from_static("no-store"));
    resp
}

async fn websocket(
    State(shared): State<Arc<Shared>>,
    ConnectInfo(peer): ConnectInfo<SocketAddr>,
    upgrade: WebSocketUpgrade,
) -> Response {
    let Ok(permit) = shared.connections.clone().try_acquire_owned() else {
        return (StatusCode::SERVICE_UNAVAILABLE, "too many connections").into_response();
    };
    // The transport cap sits above `frame_bytes` so an oversized frame gets `too_large`, not a reset.
    let transport_cap = shared.cfg.limits.frame_bytes * 4;
    upgrade
        .max_message_size(transport_cap)
        .max_frame_size(transport_cap)
        .on_upgrade(move |socket| session::run(shared, socket, peer.ip(), permit))
}
