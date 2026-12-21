//! UDP relay (§8.2) and the built-in `idle@1` server bot, which answers through it (§5.4).

use crate::ids;
use crate::limits::{Prefix, Window};
use std::collections::HashMap;
use std::net::SocketAddr;
use std::sync::{Arc, Mutex};
use std::time::{Duration, Instant};
use tokio::net::UdpSocket;

pub const MAGIC: [u8; 2] = [0x54, 0x4E];
pub const VERSION: u8 = 1;
pub const HELLO: u8 = 1;
pub const DATA: u8 = 2;
pub const BYE: u8 = 3;
/// magic (2) + version (1) + type (1) + token (16).
pub const HEADER: usize = 20;
pub const MAX_DATAGRAM: usize = 1200;
pub const DATAGRAMS_PER_SECOND: u64 = 1000;
pub const BYTES_PER_SECOND: u64 = 512 * 1024;
/// Every token of one address prefix shares this many times the per-token budget (§13).
const PREFIX_FACTOR: u64 = 8;
pub const TICKET_LIFETIME: Duration = Duration::from_secs(3600);

/// §9.1 datagram types the bot reads or writes.
const D_INPUT: u8 = 1;
const D_ACK: u8 = 2;
const D_PING: u8 = 4;
const D_PONG: u8 = 5;

pub type Token = [u8; 16];

#[derive(Debug)]
pub struct Ticket {
    pub match_id: String,
    /// None for a spectator.
    pub peer: Option<u8>,
    pub bound: Option<SocketAddr>,
    pub expires: Instant,
    datagrams: Window,
    bytes: Window,
}

/// A server-run peer that sends neutral (all zero) inputs, mirroring the ticks it receives.
#[derive(Debug)]
pub struct BotPeer {
    pub peer: u8,
    pub seats: usize,
    pub input_bytes: usize,
    pub match_tag: [u8; 4],
    /// Per sending peer: the next tick whose input the bot has not seen yet.
    next_tick: HashMap<u8, u32>,
}

#[derive(Default)]
pub struct RelayTable {
    pub tokens: HashMap<Token, Ticket>,
    /// (match, peer) → that peer's newest token.
    pub by_peer: HashMap<(String, u8), Token>,
    pub bots: HashMap<String, BotPeer>,
    prefix_windows: HashMap<Prefix, (Window, Window)>,
}

pub fn match_tag(match_id: &str) -> [u8; 4] {
    let h = ids::sha256(&[match_id.as_bytes()]);
    [h[0], h[1], h[2], h[3]]
}

impl RelayTable {
    /// Issues a token for a peer (or a spectator when `peer` is None). A peer's older token stops working.
    pub fn issue(&mut self, match_id: &str, peer: Option<u8>, now: Instant) -> Token {
        let token: Token = ids::random_bytes::<16>();
        if let Some(p) = peer {
            if let Some(old) = self.by_peer.insert((match_id.to_string(), p), token) {
                self.tokens.remove(&old);
            }
        }
        let start = now - Duration::from_secs(10);
        self.tokens.insert(
            token,
            Ticket {
                match_id: match_id.to_string(),
                peer,
                bound: None,
                expires: now + TICKET_LIFETIME,
                datagrams: Window::new(start),
                bytes: Window::new(start),
            },
        );
        token
    }

    pub fn add_bot(&mut self, match_id: &str, peer: u8, seats: usize, input_bytes: usize) {
        self.bots.insert(
            match_id.to_string(),
            BotPeer { peer, seats, input_bytes, match_tag: match_tag(match_id), next_tick: HashMap::new() },
        );
    }

    pub fn remove_match(&mut self, match_id: &str) {
        self.tokens.retain(|_, t| t.match_id != match_id);
        self.by_peer.retain(|(m, _), _| m != match_id);
        self.bots.remove(match_id);
    }

    pub fn expire(&mut self, now: Instant) {
        self.tokens.retain(|_, t| t.expires > now);
        let live: std::collections::HashSet<Token> = self.tokens.keys().copied().collect();
        self.by_peer.retain(|_, t| live.contains(t));
        self.prefix_windows.retain(|_, (w, _)| w.count_in(now, Duration::from_secs(1)) > 0);
    }

    /// Handles one datagram; returns what to send. Invalid or unauthorised datagrams return nothing.
    pub fn handle(&mut self, data: &[u8], from: SocketAddr, now: Instant) -> Vec<(SocketAddr, Vec<u8>)> {
        if data.len() > MAX_DATAGRAM || data.len() < HEADER || data[0..2] != MAGIC || data[2] != VERSION {
            return Vec::new();
        }
        let kind = data[3];
        if !(HELLO..=BYE).contains(&kind) {
            return Vec::new();
        }
        let token: Token = data[4..HEADER].try_into().expect("16 bytes");
        let Some(ticket) = self.tokens.get_mut(&token) else { return Vec::new() };
        if ticket.expires <= now {
            return Vec::new();
        }
        if ticket.bound.is_some_and(|b| b != from) {
            return Vec::new();
        }
        let n = data.len() as u64;
        let second = Duration::from_secs(1);
        if !ticket.datagrams.hit(now, second, 1, DATAGRAMS_PER_SECOND) || !ticket.bytes.hit(now, second, n, BYTES_PER_SECOND) {
            return Vec::new();
        }
        let (pd, pb) = self.prefix_windows.entry(Prefix::of(from.ip())).or_insert_with(|| (Window::new(now), Window::new(now)));
        if !pd.hit(now, second, 1, DATAGRAMS_PER_SECOND * PREFIX_FACTOR) || !pb.hit(now, second, n, BYTES_PER_SECOND * PREFIX_FACTOR) {
            return Vec::new();
        }
        let ticket = self.tokens.get_mut(&token).expect("checked");
        match kind {
            HELLO => {
                ticket.bound = Some(from);
                // The answer is the bare header: never more bytes than the HELLO itself.
                vec![(from, data[..HEADER].to_vec())]
            }
            BYE => {
                let ticket = self.tokens.remove(&token).expect("checked");
                if let Some(p) = ticket.peer {
                    self.by_peer.remove(&(ticket.match_id, p));
                }
                Vec::new()
            }
            _ => {
                if ticket.bound.is_none() || data.len() < HEADER + 1 {
                    return Vec::new();
                }
                let Some(sender) = ticket.peer else { return Vec::new() };
                let to = data[HEADER];
                let payload = &data[HEADER + 1..];
                let match_id = ticket.match_id.clone();
                if to == sender {
                    return Vec::new();
                }
                if let Some(bot) = self.bots.get_mut(&match_id).filter(|b| b.peer == to) {
                    return bot.answer(sender, payload, data.len()).into_iter().map(|d| (from, d)).collect();
                }
                let Some(target) = self
                    .by_peer
                    .get(&(match_id, to))
                    .and_then(|t| self.tokens.get(t))
                    .and_then(|t| t.bound)
                else {
                    return Vec::new();
                };
                vec![(target, framed(sender, payload))]
            }
        }
    }
}

/// A DATA datagram as the relay delivers it: `0x544E 01 02`, the sender's peer number, the payload.
fn framed(from: u8, payload: &[u8]) -> Vec<u8> {
    let mut out = Vec::with_capacity(5 + payload.len());
    out.extend_from_slice(&MAGIC);
    out.push(VERSION);
    out.push(DATA);
    out.push(from);
    out.extend_from_slice(payload);
    out
}

impl BotPeer {
    /// Answers one §9 datagram from `sender` within `budget` bytes in total (no amplification):
    /// INPUT gets zero inputs for the same ticks and an ACK; PING gets PONG; anything else nothing.
    fn answer(&mut self, sender: u8, d: &[u8], budget: usize) -> Vec<Vec<u8>> {
        if d.len() < 7 || d[0] != 1 || d[2..6] != self.match_tag || d[6] != sender {
            return Vec::new();
        }
        let mut out = Vec::new();
        let mut left = budget;
        match d[1] {
            D_INPUT if d.len() >= 12 => {
                let first = u32::from_be_bytes([d[7], d[8], d[9], d[10]]);
                let count = d[11] as u32;
                if count == 0 {
                    return Vec::new();
                }
                let next = self.next_tick.entry(sender).or_insert(0);
                if first <= *next && first.saturating_add(count) > *next {
                    *next = first.saturating_add(count);
                }
                let held = *next;
                let per_tick = self.seats * self.input_bytes;
                let fixed = 5 + 12;
                let fit = if per_tick == 0 { count } else { (left.saturating_sub(fixed) / per_tick) as u32 };
                let ticks = count.min(fit).min(255);
                if ticks > 0 {
                    let mut body = self.header(D_INPUT);
                    body.extend_from_slice(&first.to_be_bytes());
                    body.push(ticks as u8);
                    body.resize(body.len() + ticks as usize * per_tick, 0);
                    let msg = framed(self.peer, &body);
                    left -= msg.len();
                    out.push(msg);
                }
                if held > 0 && left >= 5 + 11 {
                    let mut body = self.header(D_ACK);
                    body.extend_from_slice(&(held - 1).to_be_bytes());
                    out.push(framed(self.peer, &body));
                }
            }
            D_PING if d.len() >= 15 => {
                let mut body = self.header(D_PONG);
                body.extend_from_slice(&d[7..15]);
                let msg = framed(self.peer, &body);
                if msg.len() <= left {
                    out.push(msg);
                }
            }
            _ => {}
        }
        out
    }

    fn header(&self, kind: u8) -> Vec<u8> {
        let mut h = vec![1, kind];
        h.extend_from_slice(&self.match_tag);
        h.push(self.peer);
        h
    }
}

/// Receives datagrams and answers through the table until the socket fails.
pub async fn serve(socket: Arc<UdpSocket>, table: Arc<Mutex<RelayTable>>) {
    let mut buf = vec![0u8; 2048];
    loop {
        let Ok((n, from)) = socket.recv_from(&mut buf).await else { continue };
        let sends = {
            let mut t = table.lock().unwrap_or_else(|p| p.into_inner());
            t.handle(&buf[..n], from, Instant::now())
        };
        for (to, bytes) in sends {
            let _ = socket.send_to(&bytes, to).await;
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    fn dgram(kind: u8, token: &Token, rest: &[u8]) -> Vec<u8> {
        let mut d = vec![0x54, 0x4E, 1, kind];
        d.extend_from_slice(token);
        d.extend_from_slice(rest);
        d
    }

    #[test]
    fn bot_answers_inputs_with_zero_inputs_and_an_ack_within_the_received_size() {
        let mut t = RelayTable::default();
        let now = Instant::now();
        t.add_bot("BwcHBwcHBwcHBwcHBwcHBw", 1, 3, 4);
        let token = t.issue("BwcHBwcHBwcHBwcHBwcHBw", Some(0), now);
        let a: SocketAddr = "127.0.0.1:5000".parse().unwrap();
        assert_eq!(t.handle(&dgram(HELLO, &token, &[]), a, now).len(), 1);
        let tag = match_tag("BwcHBwcHBwcHBwcHBwcHBw");
        let mut input = vec![1, 1, tag[0], tag[1], tag[2], tag[3], 0];
        input.extend_from_slice(&0u32.to_be_bytes());
        input.push(2);
        input.extend_from_slice(&[9; 8]);
        let mut d = dgram(DATA, &token, &[1]);
        d.extend_from_slice(&input);
        let out = t.handle(&d, a, now);
        let total: usize = out.iter().map(|(_, b)| b.len()).sum();
        assert!(total <= d.len(), "{total} > {}", d.len());
        assert!(!out.is_empty());
        let first = &out[0].1;
        assert_eq!(&first[..5], &[0x54, 0x4E, 1, 2, 1]);
        assert_eq!(first[5 + 1], D_INPUT);
        assert!(first[5 + 12..].iter().all(|b| *b == 0), "neutral inputs");
    }
}
