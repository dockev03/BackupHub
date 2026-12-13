#!/bin/sh
# Stand-in for restic in the E2E tests (no network, no Drive). The agent starts it with an empty environment, so it
# uses shell builtins and absolute paths only. Files next to it (written by the tests, readable by the agent user):
#   duration      seconds a `backup` lasts (JSON progress every second, then a summary; SIGINT ends it)
#   job-tag       bh-job:<id> of the last listing, so that a snapshot asked for by id carries the job's tag
#   restore-hold  1: a `restore` waits until it is 0 again (or until SIGINT), to test the cancellation
#   corrupt       1: `check` finds two errors and a broken pack (exit code 1), 0: the repository is healthy
#   no-repository 1: the repository does not exist (exit code 10) until `init` runs, which sets it back to 0
#   added         bytes a `backup` adds to the repository (data_added of its summary, default 20 MiB)
#   extra         1: two more snapshots, ANCIENT (2026-01-01, old enough to delete) and FRESH (now, never old enough)
# Two snapshots, OLD then NEW, hold a small fixed tree under /data (see `tree`).
dir=${0%/*}
old=1111111111111111111111111111111111111111111111111111111111111111
new=2222222222222222222222222222222222222222222222222222222222222222
ancient=3333333333333333333333333333333333333333333333333333333333333333
fresh=4444444444444444444444444444444444444444444444444444444444444444

cmd=
prev=
tag=
target=
includes=
after=
verify=
positional=
for arg in "$@"; do
  if [ -n "$after" ]; then
    positional="$positional $arg"
    continue
  fi
  case "$prev" in
    --tag) tag=$arg; prev=; continue ;;
    --target) target=$arg; prev=; continue ;;
    --include) includes="$includes
$arg"; prev=; continue ;;
  esac
  case "$arg" in
    version) echo "restic 0.20.0 compiled with go1.25 on linux/amd64"; exit 0 ;;
    --) after=1 ;;
    --verify) verify=1 ;;
    --tag | --target | --include) prev=$arg ;;
    snapshots | init | backup | ls | diff | restore | check) [ -z "$cmd" ] && cmd=$arg ;;
  esac
done

job_tag() {
  read -r saved < "$dir/job-tag"
  echo "$saved"
}

# The tree of a snapshot: one "path type size" line per node.
tree() {
  echo "/data dir 0"
  echo "/data/docs dir 0"
  echo "/data/photo.jpg file 2048"
  if [ "$1" = "$old" ]; then
    echo "/data/docs/rapport.txt file 120"
    echo "/data/docs/notes.md file 64"
  else
    echo "/data/docs/rapport.txt file 180"
    echo "/data/docs/budget.ods file 512"
  fi
}

extra() {
  read -r enabled < "$dir/extra"
  [ "$enabled" = 1 ]
}

snapshot_json() {
  if [ "$1" = "$old" ]; then time=2026-12-10T08:00:00Z; added=3000; files=3; bytes=2232
  elif [ "$1" = "$ancient" ]; then time=2026-01-01T08:00:00Z; added=700; files=3; bytes=2740
  elif [ "$1" = "$fresh" ]; then time=$(/bin/date -u +%Y-%m-%dT%H:%M:%SZ); added=700; files=3; bytes=2740
  else time=2026-12-11T08:00:00Z; added=700; files=3; bytes=2740; fi
  printf '{"time":"%s","tree":"74a8","paths":["/data"],"hostname":"e2e-host","username":"root","tags":["%s"],"program_version":"restic 0.20.0","summary":{"data_added":%s,"total_files_processed":%s,"total_bytes_processed":%s},"id":"%s","short_id":"%.8s"%s}' \
    "$time" "$(job_tag)" "$added" "$files" "$bytes" "$1" "$1" "$2"
}

case "$cmd" in
  init)
    echo 0 > "$dir/no-repository"
    exit 0
    ;;
  snapshots)
    if [ -n "$tag" ]; then
      # A listing: the job's tag first; a database or Compose filter finds nothing.
      job=${tag%%,*}
      echo "$job" > "$dir/job-tag"
      case "$tag" in *,*) echo '[]'; exit 0 ;; esac
      if extra; then
        printf '[%s,%s,%s,%s]\n' "$(snapshot_json "$old")" "$(snapshot_json "$new")" "$(snapshot_json "$ancient")" "$(snapshot_json "$fresh")"
      else
        printf '[%s,%s]\n' "$(snapshot_json "$old")" "$(snapshot_json "$new")"
      fi
      exit 0
    fi
    if [ -z "$positional" ]; then
      # `snapshots --latest 1` before a backup: the repository exists, unless a test asks for a first run.
      read -r missing < "$dir/no-repository"
      if [ "$missing" = 1 ]; then
        echo 'Fatal: repository does not exist' >&2
        exit 10
      fi
      echo '[]'
      exit 0
    fi
    out=
    for id in $positional; do
      case "$id" in
        "$old" | "$new") out="$out,$(snapshot_json "$id")" ;;
        "$ancient" | "$fresh")
          extra || { echo '{"message_type":"exit_error","code":1,"message":"no matching ID found for prefix"}' >&2; exit 1; }
          out="$out,$(snapshot_json "$id")"
          ;;
        *)
          echo '{"message_type":"exit_error","code":1,"message":"no matching ID found for prefix"}' >&2
          exit 1
          ;;
      esac
    done
    printf '[%s]\n' "${out#,}"
    exit 0
    ;;
  ls)
    set -- $positional
    snapshot_json "$1" ',"struct_type":"snapshot","message_type":"snapshot"'
    echo
    tree "$1" | while read -r path type size; do
      printf '{"name":"%s","type":"%s","path":"%s","size":%s,"mode":420,"mtime":"2026-12-10T07:00:00Z","struct_type":"node","message_type":"node"}\n' \
        "${path##*/}" "$type" "$path" "$size"
    done
    exit 0
    ;;
  diff)
    echo '{"message_type":"change","path":"/data/docs/rapport.txt","modifier":"M"}'
    echo '{"message_type":"change","path":"/data/docs/budget.ods","modifier":"+"}'
    echo '{"message_type":"change","path":"/data/docs/notes.md","modifier":"-"}'
    echo '{"message_type":"statistics","source_snapshot":"11111111","target_snapshot":"22222222","changed_files":1,"added":{"files":1,"dirs":0,"others":0,"data_blobs":1,"tree_blobs":1,"bytes":512},"removed":{"files":1,"dirs":0,"others":0,"data_blobs":1,"tree_blobs":1,"bytes":64}}'
    exit 0
    ;;
  restore)
    trap 'exit 1' INT
    read -r hold < "$dir/restore-hold"
    while [ "$hold" = 1 ]; do
      /bin/sleep 1
      read -r hold < "$dir/restore-hold"
    done
    snapshot=${positional# }
    count=0
    total=0
    /bin/mkdir -p "$target"
    tree "$snapshot" > "$target/.tree"
    while read -r path type size; do
      wanted=
      if [ -z "$includes" ]; then wanted=1; fi
      for include in $includes; do
        case "$path" in "$include" | "$include"/*) wanted=1 ;; esac
      done
      [ -n "$wanted" ] || continue
      if [ "$type" = dir ]; then
        /bin/mkdir -p "$target$path"
      else
        /bin/mkdir -p "$target${path%/*}"
        if [ -n "$verify" ]; then
          # A test of restoration compares the sizes: write exactly what the listing announced.
          printf "%${size}s" "" > "$target$path"
        else
          printf 'contenu de %s\n' "$path" > "$target$path"
        fi
        total=$((total + size))
      fi
      count=$((count + 1))
    done < "$target/.tree"
    /bin/rm -f "$target/.tree"
    printf '{"message_type":"summary","total_files":%s,"files_restored":%s,"total_bytes":%s,"bytes_restored":%s}\n' \
      "$count" "$count" "$total" "$total"
    exit 0
    ;;
  check)
    read -r corrupt < "$dir/corrupt"
    if [ "$corrupt" = 1 ]; then
      echo '{"message_type":"summary","num_errors":2,"broken_packs":["5555555555555555555555555555555555555555555555555555555555555555"]}'
      echo 'Fatal: repository contains errors' >&2
      exit 1
    fi
    echo 'no errors were found'
    exit 0
    ;;
  backup) ;;
  *) exit 0 ;;
esac

trap 'exit 1' INT
read -r total < "$dir/duration"
backup_added=20971520
[ -f "$dir/added" ] && read -r backup_added < "$dir/added"
i=0
while [ "$i" -lt "$total" ]; do
  /bin/sleep 1
  i=$((i + 1))
  p=$((i * 99 / total))
  printf '{"message_type":"status","seconds_elapsed":%s,"seconds_remaining":%s,"percent_done":0.%02d,"total_files":200,"files_done":%s,"total_bytes":52428800,"bytes_done":%s}\n' "$i" "$((total - i))" "$p" "$((p * 2))" "$((p * 524288))"
done
printf '{"message_type":"summary","files_new":150,"files_changed":10,"files_unmodified":40,"data_added":%s,"total_bytes_processed":52428800,"total_duration":%s.5,"snapshot_id":"%064d"}\n' "$backup_added" "$total" 7
exit 0
