#!/bin/bash
# ds.sh start WORLD_DIR | stop | status : the rig's Magnetar Interim server (Linux) with this
# checkout's Performance plugin, the probe and DirectTransport, admins for the rig's clients.
#   PSS=0|1     sets FixPendingStateSync (unset: the plugin default)
#   CPUS=...    pins the server (taskset), default 0-7
#   PROBE_CHECK=1 makes the probe check for lost state groups every 10 s (costs a hitch)
#   PROBE_CHECK_EVERY=N also checks every N ticks (functional runs only, costs ms per check)
set -euo pipefail
source "$(dirname "$0")/rig.env"
CFG=$ROOT/magnetar
DATA=$ROOT/data
CPUS=${CPUS:-0-7}
PERF_ID=454B0F55-C727-4DAB-B1A9-5AE6050A0932

pid() { local p; p=$(cat $ROOT/server.pid 2>/dev/null) || return 1; tr '\0' ' ' </proc/$p/cmdline 2>/dev/null | grep -q -- "$CFG" && echo $p; }

case "$1" in
start)
  WORLD=$2; NAME=$(basename "$WORLD")
  pid >/dev/null && { echo "already running"; exit 1; }
  mkdir -p $CFG/Sources $CFG/Profiles $DATA/Saves
  cat > $CFG/Sources/sources.xml <<X
<?xml version="1.0" encoding="utf-8"?>
<SourcesConfig xmlns:xsi="http://www.w3.org/2001/XMLSchema-instance" xmlns:xsd="http://www.w3.org/2001/XMLSchema">
  <ShowWarning>false</ShowWarning><MaxSourceAge>2</MaxSourceAge><LocalHubSources />
  <RemoteHubSources><RemoteHub><Name>Magnetar Hub</Name><Repo>CometWorks/magnetar-hub</Repo><Branch>main</Branch><Enabled>true</Enabled><Trusted>true</Trusted></RemoteHub></RemoteHubSources>
  <RemotePluginSources />
  <LocalPluginSources>
    <LocalPlugin><Name>state-sync-probe</Name><Folder>$HERE/probe-plugin</Folder><File>StateSyncProbe.xml</File><Enabled>true</Enabled></LocalPlugin>
    <LocalPlugin><Name>direct-transport</Name><Folder>$DT_SRC</Folder><File>DirectTransportServer.xml</File><Enabled>true</Enabled></LocalPlugin>
    <LocalPlugin><Name>performance</Name><Folder>$REPO</Folder><File>PerformanceServer.xml</File><Enabled>true</Enabled></LocalPlugin>
  </LocalPluginSources><ModSources />
</SourcesConfig>
X
  DEV=""; for id in state-sync-probe direct-transport $PERF_ID; do DEV="$DEV<LocalFolderConfig><Id>$id</Id><DebugBuild>false</DebugBuild></LocalFolderConfig>"; done
  cat > $CFG/Profiles/Current.xml <<X
<?xml version="1.0" encoding="utf-8"?>
<Profile xmlns:xsi="http://www.w3.org/2001/XMLSchema-instance" xmlns:xsd="http://www.w3.org/2001/XMLSchema"><Name>Current</Name><GitHub /><DevFolder>$DEV</DevFolder><Local /><Mods /></Profile>
X
  if [ -n "${PSS:-}" ]; then
    PC=$DATA/Performance.cfg
    [ -f $PC ] || printf '<?xml version="1.0" encoding="utf-8"?>\n<PerformanceConfig>\n</PerformanceConfig>\n' > $PC
    sed -i '/^  <FixPendingStateSync>/d' $PC
    v=false; [ "$PSS" = 1 ] && v=true
    sed -i "s#</PerformanceConfig>#  <FixPendingStateSync>$v</FixPendingStateSync>\n</PerformanceConfig>#" $PC
  fi
  # Fresh world copy every start, so runs don't drift
  rm -rf "$DATA/Saves/$NAME"; cp -r "$WORLD" "$DATA/Saves/$NAME"; rm -f "$DATA/Saves/$NAME"/*.sbsB5
  sed -i -E 's#<OnlineMode>[A-Z]+</OnlineMode>#<OnlineMode>PUBLIC</OnlineMode>#; s#<AutoSaveInMinutes>[0-9]+</AutoSaveInMinutes>#<AutoSaveInMinutes>0</AutoSaveInMinutes>#; s#<TrashRemovalEnabled>true</TrashRemovalEnabled>#<TrashRemovalEnabled>false</TrashRemovalEnabled>#; s#<MaxPlayers>[0-9]+</MaxPlayers>#<MaxPlayers>16</MaxPlayers>#' "$DATA/Saves/$NAME/Sandbox.sbc" "$DATA/Saves/$NAME/Sandbox_config.sbc" 2>/dev/null || true
  ADMINS=""; for i in $(seq 0 9); do ADMINS="$ADMINS<unsignedLong>$((CLIENT_ID + i))</unsignedLong>"; done
  cat > $DATA/SpaceEngineers-Dedicated.cfg <<X
<?xml version="1.0" encoding="utf-8"?>
<MyConfigDedicated xmlns:xsi="http://www.w3.org/2001/XMLSchema-instance" xmlns:xsd="http://www.w3.org/2001/XMLSchema">
  <LoadWorld>$DATA/Saves/$NAME</LoadWorld>
  <IP>127.0.0.1</IP>
  <SteamPort>$STEAMPORT</SteamPort>
  <ServerPort>$PORT</ServerPort>
  <Administrators>$ADMINS</Administrators>
  <ServerName>$TASK</ServerName>
  <WorldName>$NAME</WorldName>
  <PauseGameWhenEmpty>false</PauseGameWhenEmpty>
  <AutoRestartEnabled>false</AutoRestartEnabled>
  <AutoUpdateEnabled>false</AutoUpdateEnabled>
  <IgnoreLastSession>true</IgnoreLastSession>
  <RemoteApiEnabled>false</RemoteApiEnabled>
  <AutodetectDependencies>true</AutodetectDependencies>
  <NetworkType>steam</NetworkType>
</MyConfigDedicated>
X
  rm -f $ROOT/tick.log; : > $ROOT/server.log
  cd $MAG
  PROBE_CHECK=${PROBE_CHECK:-0} PROBE_CHECK_EVERY=${PROBE_CHECK_EVERY:-0} PROBE_REPLICATION=1 PROBE_LOG=$ROOT/tick.log SE_DIRECT_TRANSPORT=1 \
    setsid taskset -c $CPUS ./MagnetarInterim.bin -multiInstance -stableLogs -noimplicitmod -consent deny \
    -config $CFG -ds64 $DS64 -path $DATA >$ROOT/server.log 2>&1 </dev/null &
  echo $! > $ROOT/server.pid; echo "started $(cat $ROOT/server.pid)"
  ;;
wait)
  # waits until the server logs "Game ready" and two probe lines
  s=$(date +%s)
  while :; do
    p=$(pid) || { echo "DIED"; tail -20 $ROOT/server.log; exit 1; }
    if grep -q "Game ready" $ROOT/server.log && [ "$(cat $ROOT/tick.log 2>/dev/null | wc -l)" -ge 2 ]; then echo "READY after $(( $(date +%s)-s ))s"; exit 0; fi
    [ $(( $(date +%s)-s )) -gt ${2:-1500} ] && { echo TIMEOUT; exit 2; }
    sleep 10
  done ;;
stop)
  p=$(pid) || { echo "not running"; exit 0; }
  kill -9 $p; rm -f $ROOT/server.pid; echo "killed $p" ;;
status)
  p=$(pid) && echo "running $p" || echo "not running"
  tail -2 $ROOT/tick.log 2>/dev/null || true ;;
esac
