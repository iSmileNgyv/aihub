use std::path::PathBuf;

use aihub_station::{StationMode, registry_for};
use anyhow::{Context, bail};
use clap::{Parser, Subcommand};
use runner_sdk::{RunExit, Runner, Url, Zeroizing, enroll};
use tokio_util::sync::CancellationToken;

const VERSION: &str = env!("CARGO_PKG_VERSION");

#[derive(Parser)]
#[command(version, about = "AI Hub station runner")]
struct Cli {
    #[arg(long, env = "AIHUB_STATION_STATE", default_value = ".aihub-station")]
    state_dir: PathBuf,
    #[command(subcommand)]
    command: Command,
}

#[derive(Subcommand)]
enum Command {
    Enroll {
        #[arg(long)]
        hub: Url,
        #[arg(
            long,
            required_unless_present = "token_file",
            conflicts_with = "token_file"
        )]
        token: Option<String>,
        #[arg(long)]
        token_file: Option<PathBuf>,
    },
    Run,
    #[command(hide = true)]
    CodexCommandProxy,
}

#[derive(serde::Deserialize)]
struct StationConfig {
    workspaces_dir: PathBuf,
    #[serde(default)]
    mode: StationMode,
}

#[tokio::main]
async fn main() -> anyhow::Result<()> {
    let cli = Cli::parse();
    if matches!(cli.command, Command::CodexCommandProxy) {
        return Ok(aihub_station::codex_command_proxy().await?);
    }
    let config: StationConfig = serde_json::from_slice(
        &std::fs::read(cli.state_dir.join("station.json")).context("Read station.json")?,
    )?;
    let workspaces = if config.workspaces_dir.is_absolute() {
        config.workspaces_dir
    } else {
        cli.state_dir.join(config.workspaces_dir)
    };
    let registry = registry_for(&workspaces, config.mode)?;
    match cli.command {
        Command::Enroll {
            hub,
            token,
            token_file,
        } => {
            let token = match (token, token_file) {
                (Some(token), _) => token,
                (_, Some(path)) => std::fs::read_to_string(path)
                    .context("Read token file")?
                    .trim()
                    .to_owned(),
                _ => bail!("An enrollment token is required"),
            };
            let config = enroll(
                &cli.state_dir,
                hub,
                Zeroizing::new(token),
                config.mode.kind(),
                VERSION,
                registry.capabilities(),
            )
            .await?;
            println!("Enrolled {}", config.runner_id);
        }
        Command::Run => {
            let runner = Runner::open(&cli.state_dir, VERSION, registry)?;
            let shutdown = CancellationToken::new();
            let signals = tokio::spawn(wait_for_shutdown(shutdown.clone()));
            let outcome = runner.run(shutdown).await;
            signals.abort();
            match outcome? {
                RunExit::Shutdown => {}
                RunExit::Unauthorized => bail!("Runner authorization failed"),
                RunExit::DuplicateRunner => {
                    bail!("Another connection is using this runner identity")
                }
            }
        }
        Command::CodexCommandProxy => unreachable!(),
    }
    Ok(())
}

async fn wait_for_shutdown(shutdown: CancellationToken) {
    use tokio::signal::unix::{SignalKind, signal};
    match signal(SignalKind::terminate()) {
        Ok(mut terminate) => {
            tokio::select! {
                _ = tokio::signal::ctrl_c() => {}
                _ = terminate.recv() => {}
            }
        }
        Err(_) => {
            let _ = tokio::signal::ctrl_c().await;
        }
    }
    shutdown.cancel();
}
