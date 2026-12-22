use tfnet_server::config::{Command, Config, USAGE};

#[tokio::main]
async fn main() {
    let args: Vec<String> = std::env::args().skip(1).collect();
    let cfg = match Config::command(&args, &|k| std::env::var(k).ok()) {
        Ok(Command::Help) => {
            println!("{USAGE}");
            return;
        }
        Ok(Command::Run(cfg)) => *cfg,
        Err(e) => {
            eprintln!("{e}");
            std::process::exit(2);
        }
    };
    // RUST_LOG filters the logs (for example RUST_LOG=tfnet_server=debug); the default is info.
    let filter = tracing_subscriber::EnvFilter::try_from_default_env().unwrap_or_else(|_| "info".into());
    tracing_subscriber::fmt().with_env_filter(filter).init();
    let running = match tfnet_server::start(cfg).await {
        Ok(r) => r,
        Err(e) => {
            eprintln!("startup failed: {e}");
            std::process::exit(1);
        }
    };
    tokio::select! {
        _ = stop_signal() => {
            tracing::info!("stopping");
            running.shutdown().await;
            let _ = tokio::time::timeout(std::time::Duration::from_secs(5), running.task).await;
        }
        _ = wait_for_task(&running) => tracing::error!("server task ended"),
    }
}

async fn wait_for_task(running: &tfnet_server::Running) {
    while !running.task.is_finished() {
        tokio::time::sleep(std::time::Duration::from_millis(500)).await;
    }
}

/// Ctrl-C, or SIGTERM (what `docker stop` and systemd send).
async fn stop_signal() {
    #[cfg(unix)]
    {
        let mut term =
            tokio::signal::unix::signal(tokio::signal::unix::SignalKind::terminate()).expect("SIGTERM handler");
        tokio::select! {
            _ = tokio::signal::ctrl_c() => {}
            _ = term.recv() => {}
        }
    }
    #[cfg(not(unix))]
    {
        let _ = tokio::signal::ctrl_c().await;
    }
}
