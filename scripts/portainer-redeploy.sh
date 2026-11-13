#!/usr/bin/env bash
# SPDX-License-Identifier: GPL-3.0-or-later
#
# Redeploys the stack through Portainer's own API, which is the only thing that
# actually picks up a rebuilt image.
#
# "docker restart" does not: a container is bound to the image it was CREATED
# from, so it keeps serving the old build while reporting healthy. Only a
# recreate helps, and Portainer owns this stack.
#
# WHY THIS TALKS TO PORTAINER DIRECTLY rather than through the MCP connector:
# the update endpoint takes the environment variables as part of the payload,
# and the connector redacts their values on the way out. Sending back what it
# returned would write the string "[REDACTED]" into the WheresTheBus password
# and the APNs configuration -- and the container would come up healthy while
# doing it. Read here, the values are the real ones and make a faithful
# round-trip.
#
# Usage:
#   scripts/portainer-redeploy.sh [stack-name]          # default: whenwillthebus
#   scripts/portainer-redeploy.sh --pull magicmovienight # image from a registry
#   scripts/portainer-redeploy.sh --set-cleanup          # road matching + run review
#   scripts/portainer-redeploy.sh --set-travel           # drive times to the stop
#   scripts/portainer-redeploy.sh --set-mqtt             # publish to Home Assistant
#
# Configuration, in order of preference:
#   PORTAINER_URL       e.g. http://192.168.1.143:9000
#   PORTAINER_API_KEY   Portainer -> My account -> Access tokens
#
# Both fall back to the values already configured for the Portainer MCP server
# in ~/.claude.json, so on this machine it usually needs no setup at all.

set -euo pipefail

# --help, and rejecting arguments rather than ignoring them.
. "$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)/_common.sh"
wwtb_help "${BASH_SOURCE[0]}" "$@"

SET_MEDIA=0
SET_ADMIN=0
SET_CLEANUP=0
SET_TRAVEL=0
SET_MQTT=0
PULL=0
while [ $# -gt 0 ]; do
  case "$1" in
    --set-media) SET_MEDIA=1; shift ;;
    --set-admin) SET_ADMIN=1; shift ;;
    # Road matching and run review. Adds the two settings to the stack file and
    # points the roads at scripts/install-roads.sh's server; the Anthropic key
    # is left for you to paste into Portainer, because it is a secret.
    --set-cleanup) SET_CLEANUP=1; shift ;;
    # "Can I beat the bus to the stop?" Adds the drive-time settings; the
    # TomTom key, a secret, is left for you to paste into Portainer.
    --set-travel) SET_TRAVEL=1; shift ;;
    # Home Assistant over MQTT. Creates a broker user on the Mosquitto that
    # Home Assistant's MQTT integration uses, with a password generated here
    # and never printed, and adds the four settings to the stack.
    --set-mqtt) SET_MQTT=1; shift ;;
    # For a stack whose image comes from a REGISTRY rather than being built on
    # the host. Without it Portainer reuses whatever is already pulled, so a
    # redeploy after a CI build quietly redeploys the old image.
    --pull) PULL=1; shift ;;
    -*) wwtb_unknown "${BASH_SOURCE[0]}" "$1" ;;
    *) break ;;
  esac
done

STACK_NAME="${STACK_NAME:-${1:-whenwillthebus}}"

# ---------------------------------------------------------------- credentials
read -r RESOLVED_URL RESOLVED_KEY <<<"$(python3 - <<'PY'
import json, os, pathlib

url = os.environ.get("PORTAINER_URL", "")
key = os.environ.get("PORTAINER_API_KEY", "")

# The Portainer MCP server is configured with exactly these two values on this
# machine. Reusing them keeps one credential rather than two that drift.
if not (url and key):
    config = pathlib.Path.home() / ".claude.json"
    if config.exists():
        try:
            data = json.loads(config.read_text())
        except ValueError:
            data = {}

        def servers(node):
            if isinstance(node, dict):
                for name, value in node.items():
                    if name.lower() == "mcpservers" and isinstance(value, dict):
                        for server, config in value.items():
                            if "portainer" in server.lower():
                                yield config.get("env", {}) or {}
                    else:
                        yield from servers(value)
            elif isinstance(node, list):
                for value in node:
                    yield from servers(value)

        for env in servers(data):
            url = url or env.get("PORTAINER_URL", "")
            key = key or env.get("PORTAINER_API_KEY", "")
            if url and key:
                break

print(url or "-", key or "-")
PY
)"

[ "$RESOLVED_URL" != "-" ] || { echo "error: no PORTAINER_URL, and none configured for the MCP server." >&2; exit 1; }
[ "$RESOLVED_KEY" != "-" ] || {
  cat >&2 <<'KEY'
error: no PORTAINER_API_KEY.

Create one in Portainer -> My account -> Access tokens, then either export it
or let this script read the one the Portainer MCP server already uses.
KEY
  exit 1
}

export PORTAINER_URL="$RESOLVED_URL" PORTAINER_API_KEY="$RESOLVED_KEY" STACK_NAME SET_MEDIA SET_ADMIN SET_CLEANUP SET_TRAVEL SET_MQTT PULL
export ROADS_URL="${ROADS_URL:-http://${WWTB_HOST:-192.168.3.151}:${WWTB_ROADS_PORT:-5005}}"
export MQTT_HOST="${MQTT_HOST:-${WWTB_HOST:-192.168.3.151}}" MQTT_USERNAME="${MQTT_USERNAME:-whenwillthebus}"
export BROKER_SSH="${WWTB_USER:-scottwolf}@${WWTB_HOST:-192.168.3.151}" BROKER_CONTAINER="${BROKER_CONTAINER:-mosquitto_container}"

echo "==> Portainer $PORTAINER_URL"

python3 - <<'PY'
import json, os, sys, urllib.request, urllib.error

# A STACK VARIABLE IS NOT A CONTAINER VARIABLE. Portainer substitutes these
# into the compose file; only what the file then passes to the service reaches
# the process. Setting them alone left the worker with no media configuration
# at all and nothing anywhere saying why, so the file is edited to match.
MOVIES_BLOCK = """
      # MagicMovieNight, for the admin screen's "what to watch tonight".
      # Blank turns the section off; nothing else depends on it.
      WWTB_Media__MovieNightUrl: ${MOVIENIGHT_URL}
"""

ADMIN_BLOCK = """
      # A SECOND key, for the one phone allowed to see the others and send them
      # notifications. Unset means nobody can, which is the right default.
      WWTB_Api__AdminKey: ${WWTB_ADMIN_KEY}
"""

CLEANUP_BLOCK = """
      # Tidying each finished run: roads from scripts/install-roads.sh's OSRM on
      # this host, and a review by Claude of a summary with no coordinates in
      # it. Either blank turns that half off.
      WWTB_Cleanup__RoadsUrl: ${ROADS_URL}
      WWTB_Cleanup__AnthropicApiKey: ${ANTHROPIC_API_KEY}
"""

TRAVEL_BLOCK = """
      # "Can I get to the stop before the bus?" -- empty-road times from the
      # roads server, live traffic from TomTom for one trip when it is asked.
      WWTB_Travel__RoadsUrl: ${ROADS_URL}
      WWTB_Travel__TomTomApiKey: ${TOMTOM_API_KEY}
      # Live traffic along the bus's route, recorded during each run, from
      # Apple Maps: the Maps key's id; its .p8 goes in secrets/ as MapsKey.p8.
      WWTB_Travel__AppleMapsKeyId: ${APPLE_MAPS_KEY_ID}
"""

MQTT_BLOCK = """
      # Each rider's bus, published to Home Assistant over MQTT with discovery
      # (sensor.whenwillthebus_<first name>_*). Blank host turns it off.
      WWTB_HomeAssistant__Host: ${MQTT_HOST}
      WWTB_HomeAssistant__Port: ${MQTT_PORT}
      WWTB_HomeAssistant__Username: ${MQTT_USERNAME}
      WWTB_HomeAssistant__Password: ${MQTT_PASSWORD}
"""

MEDIA_BLOCK = """
      # Radarr and Sonarr, for the household's watch requests. Set by
      # scripts/configure-media.sh, which reads the keys from the instances
      # themselves rather than asking anybody to copy them about.
      WWTB_Media__Radarr__Url: ${RADARR_URL}
      WWTB_Media__Radarr__ApiKey: ${RADARR_API_KEY}
      WWTB_Media__Radarr__RootFolder: ${RADARR_ROOT}
      WWTB_Media__Radarr__QualityProfileId: ${RADARR_PROFILE}

      WWTB_Media__Sonarr__Url: ${SONARR_URL}
      WWTB_Media__Sonarr__ApiKey: ${SONARR_API_KEY}
      WWTB_Media__Sonarr__RootFolder: ${SONARR_ROOT}
      WWTB_Media__Sonarr__QualityProfileId: ${SONARR_PROFILE}
"""

BASE = os.environ["PORTAINER_URL"].rstrip("/")
KEY = os.environ["PORTAINER_API_KEY"]
NAME = os.environ["STACK_NAME"]

def call(path, method="GET", body=None):
    data = json.dumps(body).encode() if body is not None else None
    request = urllib.request.Request(
        f"{BASE}/api{path}", data=data, method=method,
        headers={"X-API-Key": KEY, "Content-Type": "application/json"})
    try:
        raw = urllib.request.urlopen(request, timeout=60).read()
        return json.loads(raw) if raw else {}
    except urllib.error.HTTPError as error:
        sys.exit(f"error: {method} {path} -> HTTP {error.code}\n{error.read().decode()[:400]}")
    except urllib.error.URLError as error:
        sys.exit(f"error: cannot reach Portainer at {BASE}: {error.reason}")

stacks = call("/stacks")
stack = next((s for s in stacks if s.get("Name") == NAME), None)
if stack is None:
    sys.exit(f"error: no stack named {NAME}. Found: {[s.get('Name') for s in stacks]}")

stack_id = stack["Id"]
endpoint_id = stack["EndpointId"]
env = stack.get("Env") or []
print(f"==> Stack {NAME} (id {stack_id}, environment {endpoint_id}) with {len(env)} variable(s)")

# REFUSE RATHER THAN CLOBBER. The update replaces the environment wholesale, so
# anything less than the real values here would silently blank the WheresTheBus
# password and the APNs configuration -- on a container that then comes up
# reporting healthy.
redacted = [v.get("name") for v in env if str(v.get("value", "")).strip("[]").upper() == "REDACTED"]
if redacted:
    sys.exit(f"error: refusing to update -- these came back redacted: {redacted}")

blank = [v.get("name") for v in env if v.get("value", "") == ""]
if blank:
    print(f"    note: empty on the server already, and left that way: {blank}")

content = call(f"/stacks/{stack_id}/file").get("StackFileContent", "")
if not content.strip():
    sys.exit("error: the stack file came back empty; refusing to write it back")

if os.environ.get("SET_ADMIN") == "1" and "WWTB_Api__AdminKey" not in content:
    marker = "      Logging__LogLevel__Default:"
    if marker not in content:
        sys.exit("error: cannot find where to add the admin key in the stack file")

    content = content.replace(marker, ADMIN_BLOCK.rstrip() + "\n\n" + marker, 1)
    print("==> Adding the admin key to the stack file")

if os.environ.get("SET_ADMIN") == "1":
    by_name = {v.get("name"): v for v in env}
    if "WWTB_ADMIN_KEY" in by_name:
        print("==> An admin key is already set; leaving it alone")
    else:
        # Generated HERE and never printed. It is written into Portainer, read
        # back by the scripts that need it, and typed into the app once from
        # Portainer's own editor -- so it has no reason to pass through a
        # terminal, a shell history or a transcript.
        import secrets
        env.append({"name": "WWTB_ADMIN_KEY", "value": secrets.token_urlsafe(32)})
        print("==> Generated an admin key (find it in Portainer: Stacks -> whenwillthebus -> Editor)")

if os.environ.get("SET_CLEANUP") == "1":
    if "WWTB_Cleanup__RoadsUrl" not in content:
        marker = "      Logging__LogLevel__Default:"
        if marker not in content:
            sys.exit("error: cannot find where to add the cleanup settings in the stack file")

        content = content.replace(marker, CLEANUP_BLOCK.rstrip() + "\n\n" + marker, 1)
        print("==> Adding road matching and run review to the stack file")

    by_name = {v.get("name"): v for v in env}
    if "ROADS_URL" in by_name:
        by_name["ROADS_URL"]["value"] = os.environ["ROADS_URL"]
    else:
        env.append({"name": "ROADS_URL", "value": os.environ["ROADS_URL"]})

    # The key is never generated, printed or passed through here: it is
    # created in the Anthropic Console and pasted into Portainer.
    if "ANTHROPIC_API_KEY" not in by_name:
        env.append({"name": "ANTHROPIC_API_KEY", "value": ""})
        print("==> Add ANTHROPIC_API_KEY in Portainer (Stacks -> whenwillthebus -> Environment) to turn on run review")

if os.environ.get("SET_TRAVEL") == "1":
    if "WWTB_Travel__RoadsUrl" not in content:
        marker = "      Logging__LogLevel__Default:"
        if marker not in content:
            sys.exit("error: cannot find where to add the travel settings in the stack file")

        content = content.replace(marker, TRAVEL_BLOCK.rstrip() + "\n\n" + marker, 1)
        print("==> Adding drive times to the stack file")

    by_name = {v.get("name"): v for v in env}
    if "ROADS_URL" not in by_name:
        env.append({"name": "ROADS_URL", "value": os.environ["ROADS_URL"]})

    if "TOMTOM_API_KEY" not in by_name:
        env.append({"name": "TOMTOM_API_KEY", "value": ""})
        print("==> Add TOMTOM_API_KEY in Portainer (Stacks -> whenwillthebus -> Environment) for live traffic")

    # Added on its own, for a stack that had the travel block before Apple Maps.
    if "WWTB_Travel__AppleMapsKeyId" not in content:
        anchor = "      WWTB_Travel__TomTomApiKey: ${TOMTOM_API_KEY}\n"
        if anchor not in content:
            sys.exit("error: cannot find where to add the Apple Maps key id in the stack file")
        content = content.replace(
            anchor, anchor + "      WWTB_Travel__AppleMapsKeyId: ${APPLE_MAPS_KEY_ID}\n", 1)
        print("==> Adding the Apple Maps key id to the stack file")

    if "APPLE_MAPS_KEY_ID" not in by_name:
        env.append({"name": "APPLE_MAPS_KEY_ID", "value": os.environ.get("APPLE_MAPS_KEY_ID", "")})
        if not os.environ.get("APPLE_MAPS_KEY_ID"):
            print("==> Set APPLE_MAPS_KEY_ID in Portainer, and put MapsKey.p8 in secrets/, for live traffic")

if os.environ.get("SET_MQTT") == "1":
    if "WWTB_HomeAssistant__Host" not in content:
        marker = "      Logging__LogLevel__Default:"
        if marker not in content:
            sys.exit("error: cannot find where to add the Home Assistant settings in the stack file")

        content = content.replace(marker, MQTT_BLOCK.rstrip() + "\n\n" + marker, 1)
        print("==> Adding Home Assistant (MQTT) to the stack file")

    by_name = {v.get("name"): v for v in env}
    for name, value in (("MQTT_HOST", os.environ["MQTT_HOST"]), ("MQTT_PORT", "1883"),
                        ("MQTT_USERNAME", os.environ["MQTT_USERNAME"])):
        if name not in by_name:
            env.append({"name": name, "value": value})

    if by_name.get("MQTT_PASSWORD", {}).get("value"):
        print("==> A broker password is already set; leaving it and the broker user alone")
    else:
        # Generated HERE and handed to the broker on stdin, so it never appears
        # in a terminal, a shell history, a transcript or a process list on
        # this machine. The broker's password file is backed up first.
        import secrets, subprocess
        password = secrets.token_urlsafe(32)
        user = os.environ["MQTT_USERNAME"]
        container = os.environ["BROKER_CONTAINER"]
        remote = (
            "set -e; "
            f"sudo docker exec {container} cp /mosquitto/config/passwords.txt "
            "/mosquitto/config/passwords.txt.bak-$(date +%Y%m%d%H%M%S); "
            f"sudo docker exec -i {container} sh -c 'read -r p; "
            f"mosquitto_passwd -b /mosquitto/config/passwords.txt {user} \"$p\"'; "
            f"sudo docker kill -s HUP {container} >/dev/null"
        )
        result = subprocess.run(
            ["ssh", "-o", "BatchMode=yes", "-o", "ConnectTimeout=10", os.environ["BROKER_SSH"], remote],
            input=password + "\n", text=True, capture_output=True)
        if result.returncode != 0:
            sys.exit(f"error: could not create the broker user: {result.stderr.strip()[:300]}")

        by_name = {v.get("name"): v for v in env}
        if "MQTT_PASSWORD" in by_name:
            by_name["MQTT_PASSWORD"]["value"] = password
        else:
            env.append({"name": "MQTT_PASSWORD", "value": password})
        print(f"==> Created broker user {user} (password in Portainer: Stacks -> whenwillthebus -> Environment)")

if os.environ.get("SET_MEDIA") == "1" and "WWTB_Media__MovieNightUrl" not in content:
    marker = "      Logging__LogLevel__Default:"
    if marker in content:
        content = content.replace(marker, MOVIES_BLOCK.rstrip() + "\n\n" + marker, 1)
        print("==> Adding MagicMovieNight to the stack file")

if os.environ.get("SET_MEDIA") == "1" and "WWTB_Media__Radarr__Url" not in content:
    # Inserted, not templated over: this file has diverged from the repository's
    # on purpose -- real ports, the SWAG network, pull_policy -- and writing the
    # repository's version back would quietly undo all of it.
    marker = "      Logging__LogLevel__Default:"
    if marker not in content:
        sys.exit("error: cannot find where to add the media settings in the stack file")

    content = content.replace(marker, MEDIA_BLOCK.rstrip() + "\n\n" + marker, 1)
    print("==> Adding the media settings to the stack file")

if os.environ.get("SET_MEDIA") == "1":
    wanted = {
        "RADARR_URL": os.environ["RADARR_URL"],
        "RADARR_API_KEY": os.environ["RADARR_KEY"],
        "RADARR_ROOT": os.environ.get("RADARR_ROOT", ""),
        "RADARR_PROFILE": os.environ["PROFILE"],
        "SONARR_URL": os.environ["SONARR_URL"],
        "SONARR_API_KEY": os.environ["SONARR_KEY"],
        "SONARR_ROOT": os.environ.get("SONARR_ROOT", ""),
        "SONARR_PROFILE": os.environ["PROFILE"],
        "MOVIENIGHT_URL": os.environ.get("MOVIENIGHT_URL", ""),
    }

    # Anything not named here keeps the value the server already has, which is
    # what makes this safe to re-run.
    by_name = {v.get("name"): v for v in env}
    for name, value in wanted.items():
        if name in by_name:
            by_name[name]["value"] = value
        else:
            env.append({"name": name, "value": value})

    # An earlier version set these long names directly, which did nothing.
    env = [v for v in env if not str(v.get("name", "")).startswith("WWTB_Media__")]

    print(f"==> Setting {len(wanted)} media variable(s); {len(env)} in total")

pulling = os.environ.get("PULL") == "1"
print(f"==> Redeploying (recreates the containers; {'re-pulls' if pulling else 'does NOT re-pull'} the image)")
call(f"/stacks/{stack_id}?endpointId={endpoint_id}", "PUT", {
    "StackFileContent": content,
    "Env": env,
    "Prune": False,
    # False for a stack whose image was just built ON the Docker host: there is
    # nothing in a registry to pull, and asking would only fail. True for one
    # that comes from a registry, where NOT pulling silently redeploys whatever
    # is already on the box.
    "PullImage": os.environ.get("PULL") == "1",
})

print("    accepted")
PY

echo
echo "Redeployed. Portainer returns 200 the moment it accepts the request, which is"
echo "not the same as the container being back on the new image -- run this through"
echo "scripts/deploy-server.sh --redeploy to have that waited for and checked."
