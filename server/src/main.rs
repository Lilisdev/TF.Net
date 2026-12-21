use tfnet_server::config::Config;

#[tokio::main]
async fn main() {
    tracing_subscriber::fmt().with_max_level(tracing::Level::INFO).init();
    let args: Vec<String> = std::env::args().skip(1).collect();
    let cfg = match Config::from_args_and_env(&args, &|k| std::env::var(k).ok()) {
        Ok(cfg) => cfg,
        Err(e) => {
            eprintln!("{e}");
            std::process::exit(2);
        }
    };
    let running = match tfnet_server::start(cfg).await {
        Ok(r) => r,
        Err(e) => {
            eprintln!("startup failed: {e}");
            std::process::exit(1);
        }
    };
    tokio::select! {
        _ = running.task => {}
        _ = tokio::signal::ctrl_c() => tracing::info!("stopping"),
    }
}
