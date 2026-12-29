#!/bin/bash
# clients.sh setup N | start N | stop | status : headless --bare-bones SE1 clients (Pulsar Interim,
# Linux, offline) with the Remote plugin, joining the rig's server over DirectTransport.
#   CCPUS=...  pins the clients (taskset), default 8-15
set -euo pipefail
source "$(dirname "$0")/rig.env"
CPUS=${CCPUS:-8-15}
dir() { echo $HOME/.se-test/$TASK-c$1; }
data() { echo $HOME/.se-test/$TASK-c$1-data; }
cpid() { for p in $(pgrep -x Interim.bin); do tr '\0' ' ' </proc/$p/cmdline 2>/dev/null | grep -q -- "$(data $1) " && echo $p; done; true; }

case "$1" in
setup)
  for i in $(seq 0 $(($2-1))); do
    D=$(dir $i); A=$(data $i)
    rm -rf "$D" "$A"; mkdir -p "$D/Legacy/Sources" "$D/Legacy/Profiles" "$A"
    cp $PULSAR/*.bin $PULSAR/*.dll $PULSAR/*.deps.json $PULSAR/*.runtimeconfig.json "$D/"
    ln -s $PULSAR/NuGet "$D/NuGet"; ln -s $PULSAR/Libraries "$D/Libraries"
    cat > "$D/Legacy/Sources/sources.xml" <<X
<?xml version="1.0" encoding="utf-8"?>
<SourcesConfig xmlns:xsi="http://www.w3.org/2001/XMLSchema-instance" xmlns:xsd="http://www.w3.org/2001/XMLSchema">
  <ShowWarning>false</ShowWarning><MaxSourceAge>2</MaxSourceAge><LocalHubSources />
  <RemoteHubSources><RemoteHub><Name>Pulsar Hub</Name><Repo>CometWorks/se1-pulsar-hub</Repo><Branch>main</Branch><Enabled>true</Enabled><Trusted>true</Trusted></RemoteHub></RemoteHubSources>
  <RemotePluginSources />
  <LocalPluginSources>
    <LocalPlugin><Name>remote</Name><Folder>$REMOTE_SRC</Folder><File>Remote.xml</File><Enabled>true</Enabled></LocalPlugin>
    <LocalPlugin><Name>direct-transport</Name><Folder>$DT_SRC</Folder><File>DirectTransportClient.xml</File><Enabled>true</Enabled></LocalPlugin>
  </LocalPluginSources><ModSources />
</SourcesConfig>
X
    cat > "$D/Legacy/Profiles/Current.xml" <<X
<?xml version="1.0" encoding="utf-8"?>
<Profile xmlns:xsi="http://www.w3.org/2001/XMLSchema-instance" xmlns:xsd="http://www.w3.org/2001/XMLSchema"><Name>Current</Name><GitHub /><DevFolder><LocalFolderConfig><Id>remote</Id><DebugBuild>false</DebugBuild></LocalFolderConfig><LocalFolderConfig><Id>direct-transport</Id><DebugBuild>false</DebugBuild></LocalFolderConfig></DevFolder><Local /><Mods /></Profile>
X
    cat > "$A/Remote.cfg" <<X
<?xml version="1.0" encoding="utf-8"?>
<PluginConfig xmlns:xsi="http://www.w3.org/2001/XMLSchema-instance" xmlns:xsd="http://www.w3.org/2001/XMLSchema">
  <Enabled>true</Enabled><ListenIP>127.0.0.1</ListenIP><ListenPort>$((REMOTE_PORT + i))</ListenPort><AdminPassword>SpaceEngineers</AdminPassword>
</PluginConfig>
X
    # Worlds in experimental mode kick clients that are not; the rest skips the first-run screens
    {
      echo '<?xml version="1.0" encoding="utf-8"?>'
      echo '<MyObjectBuilder_ConfigData xmlns:xsi="http://www.w3.org/2001/XMLSchema-instance" xmlns:xsd="http://www.w3.org/2001/XMLSchema"><Data><dictionary>'
      for kv in ExperimentalMode=True FirstTimeRun=False WelcomeScreenCurrentStatus=1 GDPRConsent=False GDPRConsentSentUpdated=True GoodBotHints=False NewNewGameScreen=False; do
        echo "<item><Key>${kv%%=*}</Key><Value><Value xsi:type=\"xsd:string\">${kv#*=}</Value></Value></item>"
      done
      echo '</dictionary></Data></MyObjectBuilder_ConfigData>'
    } > "$A/SpaceEngineers.cfg"
  done ;;
start)
  for i in $(seq 0 $(($2-1))); do
    [ -n "$(cpid $i)" ] && { echo "c$i already running"; continue; }
    D=$(dir $i); A=$(data $i)
    (cd "$D"; PULSAR_NO_RENDER=true setsid taskset -c $CPUS $RUNTEST se1 3 -- ./Interim.bin -multiInstance -lazySteam -noprompt -noupdate -nosplash -stablelogs -sources \
      -appdata "$A" -bin64 $BIN64 --no-steam --client-id $((CLIENT_ID + i)) --client-name P$i \
      --headless --no-render --bare-bones --quality low --resolution 640x480 --no-audio --connect 127.0.0.1:$PORT >"$A/launch.log" 2>&1 </dev/null &)
    echo "c$i launching"
    # the first one compiles the dev plugins; the rest start once its Remote API answers
    if [ $i = 0 ]; then
      for t in $(seq 1 120); do curl -s -m 2 -u admin:SpaceEngineers http://127.0.0.1:$REMOTE_PORT/v1/game/state >/dev/null && break; sleep 5; done
    else sleep 20; fi
  done ;;
stop)
  for i in $(seq 0 9); do for p in $(cpid $i); do kill -9 $p && echo "killed c$i $p"; done; done ;;
status)
  for i in $(seq 0 9); do p=$(cpid $i); [ -n "$p" ] && echo "c$i $p $(ps -o rss= -p $p | awk '{printf "%.1fGB", $1/1048576}')"; done; true ;;
esac
