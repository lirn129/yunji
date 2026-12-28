#!/usr/bin/env bash
# Yunji 备份：数据库逻辑备份 + 附件目录打包，保留 14 天。
set -euo pipefail

ENV_FILE="${ENV_FILE:-/etc/yunji/yunji.env}"
DEST="${DEST:-/var/backups/yunji}"
KEEP_DAYS="${KEEP_DAYS:-14}"

# shellcheck disable=SC1090
set -a; . "$ENV_FILE"; set +a

mkdir -p "$DEST"
STAMP="$(date +%Y%m%d-%H%M%S)"

# 从 Npgsql 连接串提取参数
eval "$(python3 - "$Yunji__ConnectionString" <<'PY'
import sys, urllib.parse as u
cs = dict()
for part in sys.argv[1].split(';'):
    if not part.strip(): continue
    k, _, v = part.partition('=')
    cs[k.strip().lower()] = v.strip()
print(f"PGHOST={cs.get('host','127.0.0.1')}")
print(f"PGPORT={cs.get('port','5432')}")
print(f"PGDATABASE={cs.get('database','yunji')}")
print(f"PGUSER={cs.get('username','yunji')}")
print(f"export PGPASSWORD='{cs.get('password','')}'")
PY
)"

pg_dump --format=custom --no-owner --no-acl --file "$DEST/yunji-$STAMP.dump"

tar -czf "$DEST/blobs-$STAMP.tar.gz" -C "$(dirname "$Yunji__BlobRoot")" "$(basename "$Yunji__BlobRoot")" 2>/dev/null || true

find "$DEST" -type f -mtime "+$KEEP_DAYS" -delete
echo "备份完成: $DEST/yunji-$STAMP.dump"
