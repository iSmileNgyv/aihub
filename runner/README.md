# AI Hub runner

Build and test with Rust and Cargo. The station runs on Unix and invokes commands through `/bin/sh`.

```sh
cargo build -p aihub-station
cargo fmt --check
cargo clippy --all-targets -- -D warnings
cargo test
```

Create the station state directory and a workspace directory. Each existing worktree must have its own directory directly under `workspaces_dir`.

```sh
mkdir -m 700 .aihub-station
mkdir -p .aihub-station/workspaces/example
printf '%s\n' '{"workspaces_dir":"workspaces"}' > .aihub-station/station.json
target/debug/aihub-station enroll --hub https://hub.example --token '<enrollment-token>'
target/debug/aihub-station run
```

Use `--state-dir` before the subcommand or set `AIHUB_STATION_STATE` to select another directory. A relative `workspaces_dir` resolves from the state directory. Keep the enrollment config, identity and SQLite outbox together when restarting the same runner. After close code 4426, replace the binary with the required version and restart the service.

- `crates/runner-sdk` contains wire types, identity, connection handling, tool registration and the durable outbox.
- `crates/station` contains `aihub-station` and its five filesystem and command tools.
- `crates/mock-hub` is the loopback fixture used by the station integration tests.

`fs.read` returns UTF-8 ranges up to 256 KiB inline and transfers larger or binary ranges as blobs. `fs.write` accepts inline text or a blob and checks its size and SHA-256 before replacing a file.

`exec.run` runs a plain host subprocess with the station account's permissions. The worktree sets the starting directory. Use an isolated account or host for this MVP. See [QUESTIONS.md](QUESTIONS.md) for the wire conventions and MVP limits.
