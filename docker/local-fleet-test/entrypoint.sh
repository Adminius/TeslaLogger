#!/bin/sh
set -eu
mkdir -p /etc/teslalogger/data
touch /tmp/teslalogger-DOCKER /tmp/teslalogger-dockernet8
touch /etc/teslalogger/cmd_updated.txt
if [ ! -f /etc/teslalogger/data/settings.json ]; then
    cp /test-settings.json /etc/teslalogger/data/settings.json
fi
exec dotnet ./TeslaLoggerNET8.dll
