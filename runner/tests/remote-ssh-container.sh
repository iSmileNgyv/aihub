#!/usr/bin/env bash
set -euo pipefail

runner=$(cd "$(dirname "$0")/.." && pwd)
fixture=$(mktemp -d)
container=
image=aihub-local-sshd-test
cleanup() {
  if [[ -n "$container" ]]; then docker stop "$container" >/dev/null; fi
  rm -rf "$fixture"
}
trap cleanup EXIT
ssh-keygen -q -t ed25519 -N '' -f "$fixture/identity"
cp "$fixture/identity.pub" "$fixture/authorized_keys"
docker build -t "$image" - <<'DOCKER'
FROM postgres:17-alpine
RUN apk add --no-cache openssh-server shadow && useradd -m -p '*' fixture && mkdir -p /run/sshd /fixture && printf 'station fixture\n' > /fixture/readme
CMD ["sh", "-c", "ssh-keygen -A && install -d -o fixture -g fixture -m 0700 /home/fixture/.ssh && install -o fixture -g fixture -m 0600 /keys/authorized_keys /home/fixture/.ssh/authorized_keys && exec /usr/sbin/sshd -D -e -o PasswordAuthentication=no -o PermitRootLogin=no"]
DOCKER
container=$(docker run --rm -d -p 127.0.0.1::22 --mount "type=bind,src=$fixture,dst=/keys,readonly" "$image")
port=$(docker port "$container" 22/tcp)
for _ in {1..20}; do
  if ssh-keyscan -T 1 -p "${port##*:}" -t ed25519 127.0.0.1 > "$fixture/observed" 2>/dev/null; then break; fi
  sleep 1
done
export AIHUB_TEST_SSH_PORT="${port##*:}"
export AIHUB_TEST_SSH_HOST_KEY
AIHUB_TEST_SSH_HOST_KEY=$(docker exec "$container" cat /etc/ssh/ssh_host_ed25519_key.pub | cut -d ' ' -f1,2)
export AIHUB_TEST_SSH_IDENTITY_FILE="$fixture/identity"
cd "$runner"
cargo test --locked -p aihub-station container_read_exec_and_host_key_pinning -- --ignored
