//! Server configuration from command-line flags and `TFNET_*` environment variables.

use serde_json::{json, Value};
use std::net::SocketAddr;
use std::path::PathBuf;
use std::time::Duration;

/// Every feature `TFNET_FEATURES` may turn off.
pub const FEATURE_NAMES: [&str; 9] =
    ["lobbies", "queues", "ranked", "relay", "turn", "spectators", "server_bots", "reports", "leaderboard"];

/// The only built-in server bot (§5.4): a peer whose every input is zero bytes.
pub const IDLE_BOT: &str = "idle@1";

#[derive(Clone, Debug, PartialEq, Eq)]
pub struct Game {
    pub id: String,
    pub versions: Vec<String>,
}

#[derive(Clone, Debug)]
pub struct Config {
    pub listen: SocketAddr,
    pub relay_udp: SocketAddr,
    /// Address announced in `relay.ticket.udp`; defaults to the bound relay address.
    pub relay_public: Option<String>,
    /// URL announced as `ws` in the capabilities.
    pub public_ws: Option<String>,
    pub name: String,
    pub data_dir: PathBuf,
    pub key_file: Option<PathBuf>,
    /// Features turned off by `TFNET_FEATURES`.
    pub off: Vec<String>,
    /// Games accepted at `hello`; empty accepts every game.
    pub games: Vec<Game>,
    pub turn_secret: Option<String>,
    pub turn_urls: Vec<String>,
    /// `match.prepare.input`, which the protocol leaves to the server (see docs/NOTES-rs.md).
    pub input: Value,
    pub queue_players: usize,
    pub limits: Limits,
    pub timers: Timers,
}

#[derive(Clone, Debug)]
pub struct Limits {
    pub frame_bytes: usize,
    pub messages_per_second: u32,
    pub local_players: usize,
    pub seats: usize,
    pub spectators: usize,
    pub report_bytes: usize,
    pub report_days: u32,
    pub max_sessions: usize,
    pub max_sessions_per_prefix: usize,
}

#[derive(Clone, Debug)]
pub struct Timers {
    pub heartbeat: Duration,
    pub resume: Duration,
    pub ready: Duration,
    pub results: Duration,
    pub rate_close: Duration,
}

impl Default for Limits {
    fn default() -> Self {
        Limits {
            frame_bytes: 65536,
            messages_per_second: 20,
            local_players: 4,
            seats: 8,
            spectators: 4,
            report_bytes: 1 << 20,
            report_days: 30,
            max_sessions: 10_000,
            max_sessions_per_prefix: 256,
        }
    }
}

impl Default for Timers {
    fn default() -> Self {
        Timers {
            heartbeat: Duration::from_secs(5),
            resume: Duration::from_secs(30),
            ready: Duration::from_secs(10),
            results: Duration::from_secs(30),
            rate_close: Duration::from_secs(10),
        }
    }
}

impl Default for Config {
    fn default() -> Self {
        Config {
            listen: "127.0.0.1:8080".parse().unwrap(),
            relay_udp: "127.0.0.1:7000".parse().unwrap(),
            relay_public: None,
            public_ws: None,
            name: "TFNET".into(),
            data_dir: PathBuf::from("data"),
            key_file: None,
            off: Vec::new(),
            games: Vec::new(),
            turn_secret: None,
            turn_urls: Vec::new(),
            input: default_input(),
            queue_players: 2,
            limits: Limits::default(),
            timers: Timers::default(),
        }
    }
}

pub fn default_input() -> Value {
    json!({ "mode": "rollback", "tick_hz": 60, "input_bytes": 4, "delay": 2, "max_prediction": 8, "state_every": 60 })
}

/// Parses `TFNET_FEATURES`: a comma-separated list of `-name` entries naming features to turn off.
pub fn parse_off_list(text: &str) -> Result<Vec<String>, String> {
    let mut off = Vec::new();
    for entry in text.split(',').map(str::trim).filter(|e| !e.is_empty()) {
        let Some(name) = entry.strip_prefix('-') else {
            return Err(format!(
                "TFNET_FEATURES: '{entry}' must be written '-{entry}'; the list only turns features off"
            ));
        };
        if !FEATURE_NAMES.contains(&name) {
            return Err(format!("TFNET_FEATURES: unknown feature '{name}' (known: {})", FEATURE_NAMES.join(", ")));
        }
        off.push(name.to_string());
    }
    Ok(off)
}

/// Parses `id:version,version;id2:version`.
pub fn parse_games(text: &str) -> Result<Vec<Game>, String> {
    let mut games = Vec::new();
    for entry in text.split(';').map(str::trim).filter(|e| !e.is_empty()) {
        let (id, versions) = entry.split_once(':').ok_or_else(|| format!("games: '{entry}' must be id:version[,version]"))?;
        let versions: Vec<String> = versions.split(',').map(|v| v.trim().to_string()).filter(|v| !v.is_empty()).collect();
        if id.is_empty() || versions.is_empty() {
            return Err(format!("games: '{entry}' must be id:version[,version]"));
        }
        games.push(Game { id: id.to_string(), versions });
    }
    Ok(games)
}

const USAGE: &str = "tfnet-server [--listen ADDR] [--relay-udp ADDR] [--relay-public HOST:PORT] [--public-ws URL]
  [--name NAME] [--data-dir DIR] [--key-file FILE] [--games id:v1,v2;id2:v] [--turn-secret S] [--turn-urls U1,U2]
Each flag also reads TFNET_<FLAG> (for example TFNET_LISTEN). TFNET_FEATURES=-relay,-turn turns features off.";

impl Config {
    /// Builds the configuration from flags, falling back to environment variables, then defaults.
    pub fn from_args_and_env(args: &[String], env: &dyn Fn(&str) -> Option<String>) -> Result<Config, String> {
        let mut cfg = Config::default();
        let mut flags = std::collections::HashMap::new();
        let mut it = args.iter();
        while let Some(arg) = it.next() {
            if arg == "--help" || arg == "-h" {
                return Err(USAGE.to_string());
            }
            let Some(flag) = arg.strip_prefix("--") else {
                return Err(format!("unexpected argument '{arg}'\n{USAGE}"));
            };
            let (flag, value) = match flag.split_once('=') {
                Some((f, v)) => (f.to_string(), v.to_string()),
                None => (flag.to_string(), it.next().ok_or_else(|| format!("--{flag} needs a value"))?.clone()),
            };
            flags.insert(flag, value);
        }
        let get = |flag: &str| -> Option<String> {
            flags.get(flag).cloned().or_else(|| env(&format!("TFNET_{}", flag.to_uppercase().replace('-', "_"))))
        };
        for flag in flags.keys() {
            const KNOWN: [&str; 10] = [
                "listen", "relay-udp", "relay-public", "public-ws", "name", "data-dir", "key-file", "games",
                "turn-secret", "turn-urls",
            ];
            if !KNOWN.contains(&flag.as_str()) {
                return Err(format!("unknown flag --{flag}\n{USAGE}"));
            }
        }
        if let Some(v) = get("listen") {
            cfg.listen = v.parse().map_err(|_| format!("listen: '{v}' is not an address:port"))?;
        }
        if let Some(v) = get("relay-udp") {
            cfg.relay_udp = v.parse().map_err(|_| format!("relay-udp: '{v}' is not an address:port"))?;
        }
        cfg.relay_public = get("relay-public");
        cfg.public_ws = get("public-ws");
        if let Some(v) = get("name") {
            let n = v.chars().count();
            if n == 0 || n > 32 || v.chars().any(char::is_control) {
                return Err("name: 1 to 32 printable characters".into());
            }
            cfg.name = v;
        }
        if let Some(v) = get("data-dir") {
            cfg.data_dir = PathBuf::from(v);
        }
        cfg.key_file = get("key-file").map(PathBuf::from);
        if let Some(v) = get("games") {
            cfg.games = parse_games(&v)?;
        }
        cfg.turn_secret = get("turn-secret").filter(|s| !s.is_empty());
        if let Some(v) = get("turn-urls") {
            cfg.turn_urls = v.split(',').map(|u| u.trim().to_string()).filter(|u| !u.is_empty()).collect();
            if let Some(bad) = cfg.turn_urls.iter().find(|u| !(u.starts_with("turn:") || u.starts_with("turns:"))) {
                return Err(format!("turn-urls: '{bad}' must start with turn: or turns:"));
            }
        }
        cfg.off = parse_off_list(&env("TFNET_FEATURES").unwrap_or_default())?;
        Ok(cfg)
    }

    pub fn is_off(&self, feature: &str) -> bool {
        self.off.iter().any(|f| f == feature)
    }

    pub fn key_path(&self) -> PathBuf {
        self.key_file.clone().unwrap_or_else(|| self.data_dir.join("server.key"))
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn off_list_accepts_only_minus_entries_of_known_features() {
        assert_eq!(parse_off_list("-relay, -turn").unwrap(), vec!["relay", "turn"]);
        assert_eq!(parse_off_list("").unwrap(), Vec::<String>::new());
        assert!(parse_off_list("relay").unwrap_err().contains("-relay"));
        assert!(parse_off_list("-teleport").unwrap_err().contains("unknown feature"));
    }

    #[test]
    fn flags_override_environment() {
        let env = |k: &str| match k {
            "TFNET_NAME" => Some("ENV".to_string()),
            "TFNET_LISTEN" => Some("127.0.0.1:9".to_string()),
            _ => None,
        };
        let cfg = Config::from_args_and_env(&["--name".into(), "FLAG".into()], &env).unwrap();
        assert_eq!(cfg.name, "FLAG");
        assert_eq!(cfg.listen.port(), 9);
        assert!(Config::from_args_and_env(&["--bogus=1".into()], &env).is_err());
    }
}
