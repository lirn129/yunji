# 部署到 Linux 服务器（systemd + nginx）

假设目标目录 `/opt/knot`，服务用户 `knot`，域名 `knot.example.com`。

## 1. 构建（本机交叉发布，无需服务器装 .NET）

```bash
dotnet publish server/src/Knot.Api -c Release -r linux-x64 --self-contained true \
  -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true \
  -o build/linux-x64
```

## 2. 服务器准备（root）

```bash
useradd -r -s /usr/sbin/nologin knot
mkdir -p /opt/knot/data/blobs /etc/knot
cp knot-api /opt/knot/
cp infra/systemd/knot-api.service /etc/systemd/system/
cp infra/knot.env.example /etc/knot/knot.env   # 填入连接串与 JWT 密钥
chown -R knot:knot /opt/knot /etc/knot
chmod 600 /etc/knot/knot.env

# 首次建库（用同一份环境变量）
cd /opt/knot && set -a && . /etc/knot/knot.env && set +a
./knot-api --init-db

systemctl daemon-reload
systemctl enable --now knot-api
curl -s localhost:5099/healthz
```

## 3. nginx + TLS

```bash
cp infra/nginx/knot.conf /etc/nginx/conf.d/knot.conf
# 修改域名后
certbot --nginx -d knot.example.com
nginx -t && systemctl reload nginx
```

`knot.conf` 中已为 SSE 关闭缓冲、放开 100M 上传。

## 4. 备份

```bash
cp infra/backup.sh /usr/local/bin/knot-backup
chmod +x /usr/local/bin/knot-backup
# crontab -e
# 30 3 * * * /usr/local/bin/knot-backup
```

备份包含 `pg_dump` 与附件目录；密文备份无法在服务器上还原明文，密钥只在用户手里。

## 5. 升级

```bash
systemctl stop knot-api
cp knot-api /opt/knot/knot-api
systemctl start knot-api
```

数据库迁移在启动时自动执行（PG）。
