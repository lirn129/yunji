# 部署到 Linux 服务器（systemd + nginx）

假设目标目录 `/opt/yunji`，服务用户 `yunji`，域名 `yunji.example.com`。

## 1. 构建（本机交叉发布，无需服务器装 .NET）

```bash
dotnet publish server/src/Yunji.Api -c Release -r linux-x64 --self-contained true \
  -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true \
  -o build/linux-x64
```

## 2. 服务器准备（root）

```bash
useradd -r -s /usr/sbin/nologin yunji
mkdir -p /opt/yunji/data/blobs /etc/yunji
cp yunji-api /opt/yunji/
cp infra/systemd/yunji-api.service /etc/systemd/system/
cp infra/yunji.env.example /etc/yunji/yunji.env   # 填入连接串与 JWT 密钥
chown -R yunji:yunji /opt/yunji /etc/yunji
chmod 600 /etc/yunji/yunji.env

# 首次建库（用同一份环境变量）
cd /opt/yunji && set -a && . /etc/yunji/yunji.env && set +a
./yunji-api --init-db

systemctl daemon-reload
systemctl enable --now yunji-api
curl -s localhost:5099/healthz
```

## 3. nginx + TLS

```bash
cp infra/nginx/yunji.conf /etc/nginx/conf.d/yunji.conf
# 修改域名后
certbot --nginx -d yunji.example.com
nginx -t && systemctl reload nginx
```

`yunji.conf` 中已为 SSE 关闭缓冲、放开 100M 上传。

## 4. 备份

```bash
cp infra/backup.sh /usr/local/bin/yunji-backup
chmod +x /usr/local/bin/yunji-backup
# crontab -e
# 30 3 * * * /usr/local/bin/yunji-backup
```

备份包含 `pg_dump` 与附件目录；密文备份无法在服务器上还原明文，密钥只在用户手里。

## 5. 升级

```bash
systemctl stop yunji-api
cp yunji-api /opt/yunji/yunji-api
systemctl start yunji-api
```

数据库迁移在启动时自动执行（PG）。
