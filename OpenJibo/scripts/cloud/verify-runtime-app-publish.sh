#!/usr/bin/env bash
set -euo pipefail

image=${1:?Runtime image is required}
mode=${2:?Application publish mode is required}
case "$mode" in
  portable) suffix='' ;;
  linux-x64) suffix='/linux-x64' ;;
  *) echo 'Unknown application publish mode.' >&2; exit 1 ;;
esac

label=$(docker image inspect "$image" --format '{{index .Config.Labels "org.openjibo.application-publish"}}')
if [ "$label" != "$mode" ]; then
  echo 'Image application publish label does not match the requested mode.' >&2
  exit 1
fi

docker run --rm --pull never --network none --read-only --entrypoint sh "$image" -ec '
  for dir in /app/api /app/migrations; do
    if [ "$1" = linux-x64 ]; then
      test -s "$dir/libe_sqlite3.so"
      test ! -e "$dir/runtimes"
      foreign=$(find "$dir" -iname Microsoft.Data.SqlClient.SNI.dll -print)
      test -z "$foreign"
    fi
  done
  cat /app/api/Jibo.Cloud.Api.deps.json /app/migrations/Jibo.Cloud.Migrations.deps.json
' sh "$mode" | jq -e -s --arg mode "$mode" --arg suffix "$suffix" '
  if length == 2 and all(.[];
    .runtimeTarget.name as $name |
    ($name | type == "string" and
      (split("/") | length == (if $suffix == "" then 1 else 2 end)) and
      (split("/")[0] | test("^\\.NETCoreApp,Version=v[0-9]+\\.[0-9]+$")) and
      endswith($suffix)) and (.targets | has($name)))
  then {applicationPublish: $mode, apiRuntimeTarget: .[0].runtimeTarget.name,
        migrationsRuntimeTarget: .[1].runtimeTarget.name}
  else error("Application dependency targets do not match the requested mode")
  end
'
