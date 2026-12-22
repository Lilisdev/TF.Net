//! One WebSocket connection: `hello`, frame-size and rate limits, heartbeat, then the hub (§4, §12).

use crate::hub::{Link, Shared};
use crate::limits::{MessageRate, Prefix, RateVerdict};
use crate::proto::{error_message, Code};
use axum::extract::ws::{CloseFrame, Message, Utf8Bytes, WebSocket};
use futures_util::stream::SplitSink;
use futures_util::{SinkExt, StreamExt};
use serde_json::Value;
use std::net::IpAddr;
use std::sync::Arc;
use std::time::{Duration, Instant};
use tokio::sync::{mpsc, watch, OwnedSemaphorePermit};

/// How long the last messages and the Close frame may take once a connection is closing.
const CLOSING_BUDGET: Duration = Duration::from_secs(1);

type Sink = SplitSink<WebSocket, Message>;

/// Runs one connection. `_permit` holds its place under the global connection cap until it ends.
pub async fn run(shared: Arc<Shared>, socket: WebSocket, ip: IpAddr, _permit: OwnedSemaphorePermit) {
    let (mut sink, mut stream) = socket.split();
    let cfg = shared.cfg.clone();
    let (tx, mut rx) = mpsc::channel::<String>(cfg.limits.outbox_messages.max(1));
    let (close_tx, mut closed) = watch::channel(false);
    // A second receiver for the writes inside the loop, which `select!` cannot share with its own branch.
    let mut closing = closed.clone();
    // Moved into the hub at `hello`: this task keeps no sender, so the hub alone decides when it closes.
    let mut link = Some(Link { tx, close: close_tx });
    let heartbeat = cfg.timers.heartbeat;
    // A blocked write (a client that stopped reading) counts as silence too.
    let write_limit = heartbeat * 3;
    let mut ticker = tokio::time::interval(heartbeat);
    ticker.tick().await;
    let hello_deadline = tokio::time::sleep(cfg.timers.hello);
    tokio::pin!(hello_deadline);
    let mut last_heard = Instant::now();
    let mut rate = MessageRate::new();
    let prefix = Prefix::of(ip);
    // Set once `hello` succeeded: the hub's session and this connection's generation.
    let mut attached: Option<(u64, u64)> = None;

    loop {
        tokio::select! {
            _ = fired(&mut closed) => break,
            _ = &mut hello_deadline, if attached.is_none() => {
                let _ = send_text(&mut sink, error_message(None, Code::BadMessage, "hello is required first").to_string(), &mut closing, write_limit).await;
                break;
            }
            out = rx.recv(), if attached.is_some() => match out {
                Some(text) => {
                    if !send_text(&mut sink, text, &mut closing, write_limit).await { break; }
                }
                None => break,
            },
            incoming = stream.next() => {
                let Some(Ok(msg)) = incoming else { break };
                // Control frames show life once attached (§4.3) but never stand in for `hello`.
                if attached.is_some() {
                    last_heard = Instant::now();
                }
                let text = match msg {
                    Message::Text(t) => t,
                    Message::Binary(_) => {
                        if !send_error(&mut sink, Code::BadMessage, "binary frames are not used", &mut closing, write_limit).await { break; }
                        continue;
                    }
                    Message::Close(_) => break,
                    Message::Ping(_) | Message::Pong(_) => continue,
                };
                let now = Instant::now();
                match rate.check(now, cfg.limits.messages_per_second, cfg.timers.rate_close) {
                    RateVerdict::Allowed => {}
                    RateVerdict::Limited { notify } => {
                        if notify && !send_error(&mut sink, Code::RateLimited, "too many messages", &mut closing, write_limit).await { break; }
                        continue;
                    }
                    RateVerdict::Close => {
                        let _ = send_error(&mut sink, Code::RateLimited, "over the message rate for too long", &mut closing, write_limit).await;
                        break;
                    }
                }
                if text.len() > cfg.limits.frame_bytes {
                    if !send_error(&mut sink, Code::TooLarge, "frame over limits.frame_bytes", &mut closing, write_limit).await { break; }
                    continue;
                }
                // Messages are I-JSON (§2): a duplicate member name, a lone surrogate or a number out of
                // range makes the whole message `bad_message`.
                let value: Value = match crate::canonical::parse_message(text.as_str()) {
                    Ok(v @ Value::Object(_)) => v,
                    _ => {
                        if !send_error(&mut sink, Code::BadMessage, "not an I-JSON object", &mut closing, write_limit).await { break; }
                        continue;
                    }
                };
                match attached {
                    Some((sid, conn)) => shared.handle(sid, conn, value),
                    None => {
                        let new_link = link.take().expect("a connection says hello once");
                        match shared.hello(&value, prefix, new_link) {
                            Ok(ids) => {
                                attached = Some(ids);
                                last_heard = Instant::now();
                            }
                            Err(reply) => {
                                // The refused link (and its close signal) is gone: write without it.
                                let text = Message::Text(Utf8Bytes::from(reply.to_string()));
                                let _ = tokio::time::timeout(write_limit, sink.send(text)).await;
                                break;
                            }
                        }
                    }
                }
            },
            _ = ticker.tick() => {
                if attached.is_some() && last_heard.elapsed() >= heartbeat * 3 { break; }
                if !send_message(&mut sink, Message::Ping(Default::default()), &mut closing, write_limit).await { break; }
            }
        }
    }
    // Deliver what the hub queued just before closing (for example `error{replaced}`), within a small budget:
    // a client that stopped reading must not hold this task.
    let _ = tokio::time::timeout(CLOSING_BUDGET, async {
        rx.close();
        while let Some(text) = rx.recv().await {
            if sink.send(Message::Text(Utf8Bytes::from(text))).await.is_err() {
                return;
            }
        }
        let _ = sink.send(Message::Close(Some(CloseFrame { code: 1000, reason: Utf8Bytes::from_static("") }))).await;
    })
    .await;
    if let Some((sid, conn)) = attached {
        shared.connection_lost(sid, conn);
    }
}

/// Sends one frame. A write blocked for `limit` fails; once the hub closes the connection, the write
/// in progress gets `CLOSING_BUDGET` to finish (so the last message is not cut) and the loop ends.
async fn send_message(sink: &mut Sink, msg: Message, closed: &mut watch::Receiver<bool>, limit: Duration) -> bool {
    let write = tokio::time::timeout(limit, sink.send(msg));
    tokio::pin!(write);
    tokio::select! {
        r = &mut write => matches!(r, Ok(Ok(()))),
        _ = fired(closed) => {
            let _ = tokio::time::timeout(CLOSING_BUDGET, write).await;
            false
        }
    }
}

/// Completes once the hub fired the connection's close signal (or dropped it).
async fn fired(closed: &mut watch::Receiver<bool>) {
    let _ = closed.wait_for(|c| *c).await.map(|_| ());
}

async fn send_text(sink: &mut Sink, text: String, closed: &mut watch::Receiver<bool>, limit: Duration) -> bool {
    send_message(sink, Message::Text(Utf8Bytes::from(text)), closed, limit).await
}

async fn send_error(
    sink: &mut Sink,
    code: Code,
    message: &str,
    closed: &mut watch::Receiver<bool>,
    limit: Duration,
) -> bool {
    send_text(sink, error_message(None, code, message).to_string(), closed, limit).await
}
