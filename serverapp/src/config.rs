//! Server configuration from command-line flags and `TFNET_*` environment variables.

use serde_json::{json, Value};
use std::net::SocketAddr;
use std::path::PathBuf;
use std::time::Duration;

/// Every feature `TFNET_FEATURES` may turn off (`ranked` is the rated queue).
pub const FEATURE_NAMES: [&str; 10] =
    ["lobbies", "queues", "ranked", "relay", "turn", "direct", "spectators", "server_bots", "reports", "leaderboard"];

/// The only built-in server bot (§5.4): a peer whose every input is the agreed `neutral`.
pub const IDLE_BOT: &str = "idle@1";

#[derive(Clone, Debug, PartialEq, Eq)]
pub struct Game {
    pub id: String,
    pub versions: Vec<String>,
}

/// Everything the server needs to run. `Debug` is written by hand so that the TURN secret never
/// reaches a log.
#[derive(Clone)]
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
    /// Games accepted at `hello`; empty accepts every game. Queues serve the first one.
    pub games: Vec<Game>,
    /// Read only from `TFNET_TURN_SECRET` or `--turn-secret-file`, never from a flag (visible in `ps`).
    pub turn_secret: Option<String>,
    pub turn_urls: Vec<String>,
    /// The `input` of the server's queues (§6); lobbies bring their own (NOTES.md, "Queues").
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
    /// All stored reports together; the oldest are deleted beyond it.
    pub reports_total_bytes: u64,
    pub max_sessions: usize,
    pub max_sessions_per_prefix: usize,
    /// Open WebSocket connections, counted before `hello`.
    pub max_connections: usize,
    /// Messages queued for one connection before it counts as too slow and is closed.
    pub outbox_messages: usize,
}

#[derive(Clone, Debug)]
pub struct Timers {
    pub heartbeat: Duration,
    pub resume: Duration,
    pub ready: Duration,
    pub results: Duration,
    pub rate_close: Duration,
    /// A connection that sends no `hello` within this time is closed.
    pub hello: Duration,
    /// `queue.status` is sent again this often while waiting (§6).
    pub queue_status: Duration,
    /// Silence reports about one peer must all arrive within this time, or the match aborts (§9.2).
    pub silent_split: Duration,
}

impl std::fmt::Debug for Config {
    fn fmt(&self, f: &mut std::fmt::Formatter<'_>) -> std::fmt::Result {
        f.debug_struct("Config")
            .field("listen", &self.listen)
            .field("relay_udp", &self.relay_udp)
            .field("relay_public", &self.relay_public)
            .field("public_ws", &self.public_ws)
            .field("name", &self.name)
            .field("data_dir", &self.data_dir)
            .field("key_file", &self.key_file)
            .field("off", &self.off)
            .field("games", &self.games)
            .field("turn_secret", &self.turn_secret.as_ref().map(|_| "<redacted>"))
            .field("turn_urls", &self.turn_urls)
            .field("input", &self.input)
            .field("queue_players", &self.queue_players)
            .field("limits", &self.limits)
            .field("timers", &self.timers)
            .finish()
    }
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
            reports_total_bytes: 1 << 30,
            max_sessions: 10_000,
            max_sessions_per_prefix: 256,
            max_connections: 20_000,
            outbox_messages: 512,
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
            hello: Duration::from_secs(5),
            queue_status: Duration::from_secs(10),
            silent_split: Duration::from_secs(15),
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
            data_dir: default_data_dir(&|k| std::env::var(k).ok()).unwrap_or_else(|| PathBuf::from("tfnet-server")),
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
    json!({ "mode": "rollback", "tick_hz": 60, "input_bytes": 4, "neutral": "AAAAAA", "delay": 2, "max_prediction": 8,
            "state_every": 60 })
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
        let (id, versions) =
            entry.split_once(':').ok_or_else(|| format!("games: '{entry}' must be id:version[,version]"))?;
        let versions: Vec<String> =
            versions.split(',').map(|v| v.trim().to_string()).filter(|v| !v.is_empty()).collect();
        if id.is_empty() || versions.is_empty() {
            return Err(format!("games: '{entry}' must be id:version[,version]"));
        }
        games.push(Game { id: id.to_string(), versions });
    }
    Ok(games)
}

/// `$XDG_DATA_HOME/tfnet-server`, else `$HOME/.local/share/tfnet-server`: never the working directory,
/// so the signing key does not land in a source tree.
pub fn default_data_dir(env: &dyn Fn(&str) -> Option<String>) -> Option<PathBuf> {
    let xdg = env("XDG_DATA_HOME").filter(|d| PathBuf::from(d).is_absolute()).map(PathBuf::from);
    let base = xdg.or_else(|| env("HOME").filter(|h| !h.is_empty()).map(|h| PathBuf::from(h).join(".local/share")))?;
    Some(base.join("tfnet-server"))
}

/// `--help`, printed on standard output.
pub const USAGE: &str = "\
tfnet-server: the TF.Net 1 reference server (lobbies, matchmaking, relay; it never computes game state)

Usage: tfnet-server [OPTIONS]

  --listen ADDR             HTTP and WebSocket address (default 127.0.0.1:8080)
  --public-ws URL           the wss:// URL clients use, announced as `ws` and signed in welcome.proof.
                            The server speaks plain HTTP: put a TLS proxy in front of it. Required when
                            --listen is not a loopback address; on loopback the default
                            wss://<listen>/tfnet/1 is only for local tests (a warning says so).
  --relay-udp ADDR          UDP relay address (default 127.0.0.1:7000)
  --relay-public HOST:PORT  relay address announced in relay.ticket (default: the bound address)
  --name NAME               server name, 1 to 32 characters
  --data-dir DIR            signing key, ratings and reports
                            (default $XDG_DATA_HOME/tfnet-server or ~/.local/share/tfnet-server)
  --key-file FILE           signing key (default DIR/server.key); refused if group or others can read it
  --games ID:V1,V2;ID2:V    games and versions accepted at hello; queues serve the first game
  --turn-urls U1,U2         TURN URLs (turn: or turns:)
  --turn-secret-file FILE   TURN REST shared secret, read from FILE (or set TFNET_TURN_SECRET)
  -h, --help                this text

Every option also reads TFNET_<OPTION> (for example TFNET_LISTEN).
TFNET_FEATURES=-relay,-turn turns features off (lobbies, queues, ranked, relay, turn, direct, spectators,
server_bots, reports, leaderboard). RUST_LOG sets the log filter (default info).";

/// What the command line asks for.
#[derive(Debug)]
pub enum Command {
    Run(Box<Config>),
    Help,
}

impl Config {
    /// Reads the command line: `--help`, or the configuration to run.
    pub fn command(args: &[String], env: &dyn Fn(&str) -> Option<String>) -> Result<Command, String> {
        if args.iter().any(|a| a == "--help" || a == "-h") {
            return Ok(Command::Help);
        }
        Config::from_args_and_env(args, env).map(|c| Command::Run(Box::new(c)))
    }

    /// Builds the configuration from flags, falling back to environment variables, then defaults.
    pub fn from_args_and_env(args: &[String], env: &dyn Fn(&str) -> Option<String>) -> Result<Config, String> {
        let mut cfg = Config::default();
        let mut flags = std::collections::HashMap::new();
        let mut it = args.iter();
        while let Some(arg) = it.next() {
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
                "listen",
                "relay-udp",
                "relay-public",
                "public-ws",
                "name",
                "data-dir",
                "key-file",
                "games",
                "turn-secret-file",
                "turn-urls",
            ];
            if flag == "turn-secret" {
                return Err(
                    "--turn-secret is not accepted (it shows in ps); set TFNET_TURN_SECRET or --turn-secret-file"
                        .into(),
                );
            }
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
        if let Some(url) = &cfg.public_ws {
            check_public_ws(url)?;
        } else if !cfg.listen.ip().is_loopback() {
            return Err(format!(
                "--public-ws is required with --listen {}: clients connect over wss:// through a TLS proxy",
                cfg.listen
            ));
        }
        if let Some(v) = get("name") {
            let n = v.chars().count();
            if n == 0 || n > 32 || v.chars().any(char::is_control) {
                return Err("name: 1 to 32 printable characters".into());
            }
            cfg.name = v;
        }
        cfg.data_dir = match get("data-dir") {
            Some(v) => PathBuf::from(v),
            None => default_data_dir(env).ok_or("no --data-dir, and neither XDG_DATA_HOME nor HOME is set")?,
        };
        cfg.key_file = get("key-file").map(PathBuf::from);
        if let Some(v) = get("games") {
            cfg.games = parse_games(&v)?;
        }
        cfg.turn_secret = match (env("TFNET_TURN_SECRET").filter(|s| !s.is_empty()), get("turn-secret-file")) {
            (Some(_), Some(_)) => return Err("set TFNET_TURN_SECRET or --turn-secret-file, not both".into()),
            (Some(secret), None) => Some(secret),
            (None, Some(path)) => {
                let text = std::fs::read_to_string(&path).map_err(|e| format!("turn-secret-file {path}: {e}"))?;
                Some(text.trim().to_string()).filter(|s| !s.is_empty())
            }
            (None, None) => None,
        };
        if let Some(v) = get("turn-urls") {
            cfg.turn_urls = v.split(',').map(|u| u.trim().to_string()).filter(|u| !u.is_empty()).collect();
            if let Some(bad) = cfg.turn_urls.iter().find(|u| !(u.starts_with("turn:") || u.starts_with("turns:"))) {
                return Err(format!("turn-urls: '{bad}' must start with turn: or turns:"));
            }
        }
        cfg.off = parse_off_list(&env("TFNET_FEATURES").unwrap_or_default())?;
        if cfg.is_off("direct") && cfg.is_off("relay") {
            return Err("TFNET_FEATURES: direct and relay cannot both be off; no match could start (§3)".into());
        }
        Ok(cfg)
    }

    /// The announced `ws`: `--public-ws`, else `wss://<listen>/tfnet/1` (loopback only, for tests).
    pub fn public_ws(&self) -> String {
        self.public_ws.clone().unwrap_or_else(|| format!("wss://{}{}", self.listen, crate::WS_PATH))
    }

    pub fn is_off(&self, feature: &str) -> bool {
        self.off.iter().any(|f| f == feature)
    }

    pub fn key_path(&self) -> PathBuf {
        self.key_file.clone().unwrap_or_else(|| self.data_dir.join("server.key"))
    }
}

/// `--public-ws` is a `wss://` URL with a host and no credentials, query or fragment (§3).
fn check_public_ws(url: &str) -> Result<(), String> {
    let rest = url.strip_prefix("wss://").ok_or_else(|| format!("public-ws: '{url}' must start with wss://"))?;
    let host = rest.split('/').next().unwrap_or("");
    if host.is_empty() || rest.contains(['?', '#', '@']) {
        return Err(format!("public-ws: '{url}' needs a host and no credentials, query or fragment"));
    }
    Ok(())
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn public_ws_is_required_off_loopback_and_must_be_wss() {
        let none = |_: &str| None;
        let args = |a: &[&str]| a.iter().map(|s| s.to_string()).collect::<Vec<_>>();
        let home = |k: &str| (k == "HOME").then(|| "/home/x".to_string());
        let err = Config::from_args_and_env(&args(&["--listen", "0.0.0.0:8080"]), &home).unwrap_err();
        assert!(err.contains("--public-ws is required"), "{err}");
        let ok = Config::from_args_and_env(
            &args(&["--listen", "0.0.0.0:8080", "--public-ws", "wss://a.example/tfnet/1"]),
            &home,
        );
        assert_eq!(ok.unwrap().public_ws(), "wss://a.example/tfnet/1");
        let err = Config::from_args_and_env(&args(&["--public-ws", "ws://a.example/tfnet/1"]), &home).unwrap_err();
        assert!(err.contains("wss://"), "{err}");
        assert!(Config::from_args_and_env(&args(&["--listen", "127.0.0.1:9"]), &home).is_ok(), "loopback may omit it");
        assert!(Config::from_args_and_env(&[], &none).unwrap_err().contains("XDG_DATA_HOME"));
    }

    #[test]
    fn data_dir_defaults_to_xdg_then_home() {
        let xdg = |k: &str| match k {
            "XDG_DATA_HOME" => Some("/data/xdg".to_string()),
            "HOME" => Some("/home/x".to_string()),
            _ => None,
        };
        assert_eq!(default_data_dir(&xdg), Some(PathBuf::from("/data/xdg/tfnet-server")));
        let home = |k: &str| (k == "HOME").then(|| "/home/x".to_string());
        assert_eq!(default_data_dir(&home), Some(PathBuf::from("/home/x/.local/share/tfnet-server")));
        let relative = |k: &str| (k == "XDG_DATA_HOME").then(|| "rel".to_string());
        assert_eq!(default_data_dir(&relative), None, "a relative XDG_DATA_HOME is ignored (XDG spec)");
    }

    #[test]
    fn turn_secret_comes_from_env_or_file_only_and_debug_redacts_it() {
        let env = |k: &str| match k {
            "HOME" => Some("/home/x".to_string()),
            "TFNET_TURN_SECRET" => Some("hunter2".to_string()),
            _ => None,
        };
        let cfg = Config::from_args_and_env(&[], &env).unwrap();
        assert_eq!(cfg.turn_secret.as_deref(), Some("hunter2"));
        let shown = format!("{cfg:?}");
        assert!(!shown.contains("hunter2") && shown.contains("<redacted>"), "{shown}");
        let refused = Config::from_args_and_env(&["--turn-secret".into(), "x".into()], &env).unwrap_err();
        assert!(refused.contains("TFNET_TURN_SECRET"), "{refused}");
        assert!(matches!(Config::command(&["--help".into()], &env), Ok(Command::Help)));
    }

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
            "TFNET_DATA_DIR" => Some("/tmp/x".to_string()),
            _ => None,
        };
        let cfg = Config::from_args_and_env(&["--name".into(), "FLAG".into()], &env).unwrap();
        assert_eq!(cfg.name, "FLAG");
        assert_eq!(cfg.listen.port(), 9);
        assert!(Config::from_args_and_env(&["--bogus=1".into()], &env).is_err());
    }
}
