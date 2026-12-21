//! One WebSocket connection: `hello`, frame-size and rate limits, heartbeat, then the hub (§4, §12).

use crate::hub::{Out, Shared};
use crate::limits::{MessageRate, Prefix, RateVerdict};
use crate::proto::{error_message, Code};
use axum::extract::ws::{CloseFrame, Message, Utf8Bytes, WebSocket};
use futures_util::{SinkExt, StreamExt};
use serde_json::Value;
use std::net::IpAddr;
use std::sync::Arc;
use std::time::Instant;
use tokio::sync::mpsc;

/// Messages queued for one connection before it counts as too slow and is closed.
pub const OUTBOX_CAPACITY: usize = 512;

pub async fn run(shared: Arc<Shared>, socket: WebSocket, ip: IpAddr) {
    let (mut sink, mut stream) = socket.split();
    let (tx, mut rx) = mpsc::channel::<Out>(OUTBOX_CAPACITY);
    let cfg = shared.cfg.clone();
    let heartbeat = cfg.timers.heartbeat;
    let mut ticker = tokio::time::interval(heartbeat);
    ticker.tick().await;
    let mut last_heard = Instant::now();
    let mut rate = MessageRate::new(Instant::now());
    let prefix = Prefix::of(ip);
    // Set once `hello` succeeded: the hub's session and this connection's generation.
    let mut attached: Option<(u64, u64)> = None;

    loop {
        tokio::select! {
            out = rx.recv() => match out {
                Some(Out::Text(text)) => {
                    if sink.send(Message::Text(Utf8Bytes::from(text))).await.is_err() { break; }
                }
                Some(Out::Close) | None => break,
            },
            incoming = stream.next() => {
                let Some(Ok(msg)) = incoming else { break };
                last_heard = Instant::now();
                let text = match msg {
                    Message::Text(t) => t,
                    Message::Binary(_) => {
                        if !send_error(&mut sink, None, Code::BadMessage, "binary frames are not used").await { break; }
                        continue;
                    }
                    Message::Close(_) => break,
                    Message::Ping(_) | Message::Pong(_) => continue,
                };
                match rate.check(last_heard, cfg.limits.messages_per_second, cfg.timers.rate_close) {
                    RateVerdict::Allowed => {}
                    RateVerdict::Limited { notify } => {
                        if notify && !send_error(&mut sink, None, Code::RateLimited, "too many messages").await { break; }
                        continue;
                    }
                    RateVerdict::Close => {
                        let _ = send_error(&mut sink, None, Code::RateLimited, "over the message rate for too long").await;
                        break;
                    }
                }
                if text.len() > cfg.limits.frame_bytes {
                    if !send_error(&mut sink, None, Code::TooLarge, "frame over limits.frame_bytes").await { break; }
                    continue;
                }
                let value: Value = match serde_json::from_str(text.as_str()) {
                    Ok(v @ Value::Object(_)) => v,
                    _ => {
                        if !send_error(&mut sink, None, Code::BadMessage, "not a JSON object").await { break; }
                        continue;
                    }
                };
                match attached {
                    Some((sid, conn)) => shared.handle(sid, conn, value),
                    None => match shared.hello(&value, prefix, tx.clone()) {
                        Ok(ids) => attached = Some(ids),
                        Err(reply) => {
                            let _ = sink.send(Message::Text(Utf8Bytes::from(reply.to_string()))).await;
                            break;
                        }
                    },
                }
            },
            _ = ticker.tick() => {
                if last_heard.elapsed() >= heartbeat * 3 { break; }
                if sink.send(Message::Ping(Default::default())).await.is_err() { break; }
            }
        }
    }
    // Drain what the hub queued just before closing (for example `error{replaced}`).
    while let Ok(Out::Text(text)) = rx.try_recv() {
        if sink.send(Message::Text(Utf8Bytes::from(text))).await.is_err() {
            break;
        }
    }
    let _ = sink.send(Message::Close(Some(CloseFrame { code: 1000, reason: Utf8Bytes::from_static("") }))).await;
    if let Some((sid, conn)) = attached {
        shared.connection_lost(sid, conn);
    }
}

async fn send_error(
    sink: &mut futures_util::stream::SplitSink<WebSocket, Message>,
    re: Option<u32>,
    code: Code,
    message: &str,
) -> bool {
    let text = error_message(re, code, message).to_string();
    sink.send(Message::Text(Utf8Bytes::from(text))).await.is_ok()
}
