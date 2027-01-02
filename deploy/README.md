# DayManager 个人云服务器一键部署指南（Phase 3 · P3-4）

## 1. 启动服务
```bash
cd deploy
cp .env.example .env
# 编辑 .env 填入配置后启动
docker compose up -d --build
```

## 2. 关闭公开注册（防陌生人蹭额度）
用客户端调 `POST /api/auth/register` 注册完你自己的账号后，将 `.env` 中改为：
```env
AUTH_ALLOW_REGISTER=false
```
再执行 `docker compose up -d` 即可关闭公网注册（已注册账号登录与同步不受影响）。

## 3. HTTPS 反向代理示例（Caddy，自动申请证书）
```caddyfile
daymanager.yourdomain.com {
    reverse_proxy 127.0.0.1:5080
}
```

## 4. Nginx 反向代理示例
```nginx
server {
    listen 443 ssl http2;
    server_name daymanager.yourdomain.com;
    location / {
        proxy_pass http://127.0.0.1:5080;
        proxy_set_header Host $host;
        proxy_set_header X-Real-IP $remote_addr;
        proxy_set_header X-Forwarded-For $proxy_add_x_forwarded_for;
        proxy_read_timeout 200s;
    }
}
```
