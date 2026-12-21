//! TF.Net 1 reference server. It relays and compares opaque values and keeps lobby and match
//! bookkeeping; it never computes game state.

pub mod canonical;
pub mod config;
pub mod features;
mod handlers;
pub mod hub;
pub mod ids;
pub mod keys;
pub mod limits;
pub mod lobby;
mod lobbies;
pub mod matches;
mod queues;
pub mod proto;
pub mod ratings;
pub mod relay;
mod ending;
mod reports;
mod session;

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
    pub shared: Arc<Shared>,
    pub task: tokio::task::JoinHandle<()>,
}

/// Binds every socket, then serves in the background.
pub async fn start(cfg: Config) -> Result<Running, String> {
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
    let shared = Arc::new(Shared {
        cfg: Arc::new(cfg),
        key,
        features,
        hub: Mutex::new(Hub::new(ratings)),
        relay: relay.map(|(handle, _)| handle),
        reports_dir,
    });
    tracing::info!(server_id = %shared.key.server_id, features = ?shared.features.names_on(), "server ready");

    let ticker = shared.clone();
    tokio::spawn(async move {
        let mut every = tokio::time::interval(Duration::from_millis(100));
        loop {
            every.tick().await;
            ticker.tick(Instant::now());
        }
    });

    let app = router(shared.clone());
    let task = tokio::spawn(async move {
        let service = app.into_make_service_with_connect_info::<SocketAddr>();
        if let Err(e) = axum::serve(listener, service).await {
            tracing::error!(error = %e, "http server stopped");
        }
    });
    Ok(Running { http, relay_udp, server_id, shared, task })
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
    let ws = cfg.public_ws.clone().unwrap_or_else(|| format!("wss://{}{}", cfg.listen, WS_PATH));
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
        "tfnet": 1,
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
    // The transport cap sits above `frame_bytes` so an oversized frame gets `too_large`, not a reset.
    let transport_cap = shared.cfg.limits.frame_bytes * 4;
    upgrade
        .max_message_size(transport_cap)
        .max_frame_size(transport_cap)
        .on_upgrade(move |socket| session::run(shared, socket, peer.ip()))
}
