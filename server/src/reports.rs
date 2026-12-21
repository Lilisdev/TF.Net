//! `POST /tfnet/1/report` (§10): one report per device and match, with a single-use Bearer token.

use crate::hub::Shared;
use axum::body::Bytes;
use axum::extract::State;
use axum::http::{header, HeaderMap, StatusCode};
use axum::response::{IntoResponse, Response};
use std::sync::Arc;

pub const REPORT_PATH: &str = "/tfnet/1/report";

pub async fn post_report(State(shared): State<Arc<Shared>>, headers: HeaderMap, body: axum::body::Body) -> Response {
    let token = headers
        .get(header::AUTHORIZATION)
        .and_then(|v| v.to_str().ok())
        .and_then(|v| v.strip_prefix("Bearer "))
        .map(str::trim)
        .filter(|t| !t.is_empty() && t.len() <= 64);
    let Some(token) = token else {
        return (StatusCode::UNAUTHORIZED, "missing Bearer report token").into_response();
    };
    let cap = shared.cfg.limits.report_bytes;
    if headers
        .get(header::CONTENT_LENGTH)
        .and_then(|v| v.to_str().ok())
        .and_then(|v| v.parse::<u64>().ok())
        .is_some_and(|n| n > cap as u64)
    {
        return (StatusCode::PAYLOAD_TOO_LARGE, "report over limits.report_bytes").into_response();
    }
    let bytes: Bytes = match axum::body::to_bytes(body, cap).await {
        Ok(b) => b,
        Err(_) => return (StatusCode::PAYLOAD_TOO_LARGE, "report over limits.report_bytes").into_response(),
    };
    // The token is spent only by a report that fits.
    let Some(match_id) = shared.take_report_token(token) else {
        return (StatusCode::UNAUTHORIZED, "unknown, used or expired report token").into_response();
    };
    let name = format!("{}-{}.bin", match_id, crate::ids::hex(&crate::ids::random_bytes::<8>()));
    let path = shared.reports_dir.join(name);
    let written = tokio::task::spawn_blocking(move || std::fs::write(path, &bytes)).await;
    match written {
        Ok(Ok(())) => {
            tracing::debug!("report stored");
            StatusCode::NO_CONTENT.into_response()
        }
        _ => (StatusCode::INTERNAL_SERVER_ERROR, "could not store the report").into_response(),
    }
}
