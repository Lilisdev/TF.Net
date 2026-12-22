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

/// Deletes reports older than `max_age`, then the oldest ones until the rest fit `quota_bytes`
/// (§13: a server deletes reports after `limits.report_days`). Blocking: run it off the async workers.
/// Returns how many files it deleted.
pub fn sweep(dir: &std::path::Path, max_age: std::time::Duration, quota_bytes: u64) -> std::io::Result<usize> {
    let now = std::time::SystemTime::now();
    let mut files = Vec::new();
    for entry in std::fs::read_dir(dir)? {
        let entry = entry?;
        let meta = entry.metadata()?;
        if meta.is_file() {
            files.push((meta.modified()?, meta.len(), entry.path()));
        }
    }
    files.sort();
    let mut deleted = 0;
    let mut total: u64 = files.iter().map(|f| f.1).sum();
    for (modified, len, path) in files {
        let too_old = now.duration_since(modified).is_ok_and(|age| age >= max_age);
        if too_old || total > quota_bytes {
            std::fs::remove_file(&path)?;
            total -= len;
            deleted += 1;
        }
    }
    Ok(deleted)
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn sweep_deletes_old_reports_then_the_oldest_over_the_quota() {
        let dir =
            std::env::temp_dir().join(format!("tfnet-reports-{}", crate::ids::hex(&crate::ids::random_bytes::<6>())));
        std::fs::create_dir_all(&dir).unwrap();
        for (i, size) in [(0, 10usize), (1, 10), (2, 10)] {
            std::fs::write(dir.join(format!("r{i}.bin")), vec![0u8; size]).unwrap();
            std::thread::sleep(std::time::Duration::from_millis(20));
        }
        assert_eq!(sweep(&dir, std::time::Duration::from_secs(3600), 25).unwrap(), 1, "30 bytes over a 25-byte quota");
        assert!(!dir.join("r0.bin").exists(), "the oldest goes first");
        assert_eq!(sweep(&dir, std::time::Duration::ZERO, u64::MAX).unwrap(), 2, "every report is past a zero age");
        std::fs::remove_dir_all(dir).unwrap();
    }
}
