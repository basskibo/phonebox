#!/usr/bin/env bash
# Fork: build this checkout's agent (self-contained, like the release) and put it over the installed one
# (~/.local/share/PhoneBox/app), then restart the systemd user service. Settings in ~/.config/PhoneBox are kept.
#   tools/deploy-local.sh           agent only
#   tools/deploy-local.sh --apk     ... and the phone app over USB (adb)
set -euo pipefail
root="$(cd "$(dirname "$0")/.." && pwd)"
export PATH="$HOME/.dotnet:$PATH" DOTNET_ROOT="${DOTNET_ROOT:-$HOME/.dotnet}"
app="$HOME/.local/share/PhoneBox/app"
work="$(mktemp -d)"; trap 'rm -rf "$work"' EXIT

echo "==> Building the agent"
dotnet publish "$root/agent/PhoneBox.Agent" -c Release -f net10.0 -r linux-x64 --self-contained true \
  -p:PublishSingleFile=true -o "$work/out" --nologo -v q --disable-build-servers
# a broken dotnet can exit 0 without building anything: never stop the running agent for nothing
[ -x "$work/out/PhoneBoxAgent" ] || { echo "build produced no PhoneBoxAgent; the installed agent was left alone" >&2; exit 1; }

echo "==> Installing to $app"
systemctl --user stop phonebox.service 2>/dev/null || pkill -x PhoneBoxAgent || true
sleep 0.5
[ -d "$app.orig" ] || cp -a "$app" "$app.orig"   # the first time: keep the release build to go back to
cp -R "$work/out/." "$app/"
chmod +x "$app/PhoneBoxAgent"
systemctl --user start phonebox.service
echo "    agent restarted"

if [ "${1:-}" = "--apk" ]; then
  echo "==> Building and installing the phone app"
  (cd "$root/android" && ANDROID_HOME="${ANDROID_HOME:-$HOME/Android/Sdk}" ./gradlew -q assembleRelease)
  adb install -r "$root/android/app/build/outputs/apk/release/app-release.apk"
fi
