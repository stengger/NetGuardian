# NetGuardian 自建单协调节点部署、使用、升级与回滚指南

本文档适用于 NetGuardian **v1.11.0** 及以上版本的「双端诊断」第二阶段功能。

> **重要边界**
> - **零节点模式完整保留**：不部署协调节点时，双端诊断仍支持独立监测与零节点认证直连（`NG1`）。
> - **公开客户端零内置节点**：NetGuardian 客户端不内置任何官方或私人协调节点地址、账号或默认凭据；仅在用户粘贴自己部署的协调节点短效邀请（`NG2`）并经双方核对确认后才会保存该设备信任。
> - **仅诊断，不保证 NAT 打洞，不转发远控**：协调节点只交换双方端到端加密认证的可达候选地址，以及在直连不可达时转发端到端加密（E2EE）的固定字段诊断摘要。协调节点不提供 STUN/TURN 穿透保证，不保证双向严格 NAT 下直连成功，绝不触发自动恢复、切网、修改防火墙，也不采集键鼠、屏幕或转发任何远控流量。

---

## 1. 安全设计、默认配额与节点可见边界

- **强制 HTTPS**：服务端默认拒绝明文 HTTP；仅在同机部署反向代理（如 Nginx / Caddy）终结 TLS 时，才允许显式传入 `--allow-http-loopback`（且强制限制监听 `127.0.0.1` 或 `::1`）。客户端始终强制 `https://`、禁止 HTTP 重定向，并对每次请求的响应头与正文实施总超时保护。
- **身份、租约与权限隔离**：
  - 管理员令牌（`admin.token`，至少 32 字符，服务端仅保存或比对 SHA-256 哈希）仅用于 `/api/v1/admin/*`，不可访问设备数据。
  - 设备令牌绑定到单个 `(pairId, deviceId)`，服务端磁盘（`pairs.json`）仅存令牌 SHA-256 哈希，且严格禁止跨配对访问。
  - **授权租约**：协调节点每次合并同步（`/api/v1/pairs/{pairId}/sync`）授予有界授权租约（默认 `20` 秒，`NG_COORD_LEASE_SECONDS`）。客户端仅在当前租约有效时才允许开放直连监听、接受直连或发起新直连；节点长时失联导致租约过期或返回 `401/403` 撤权时立即停止新建直连并断开现有直连。
- **端到端密钥协商、候选地址认证与防重放**：
  - 两台电脑加入同一短效邀请（默认 5 分钟，最长 15 分钟，仅限 2 台设备一次性使用）后，在客户端本地通过 ECDH P-256 + HKDF-SHA256 协商 6 位核对码（SAS）、直连认证令牌与 AES-256-GCM 端到端密钥。
  - 候选直连端点由发送方端到端 AES-256-GCM 加密并绑定配对、方向与有效期，接收方独立验签并校验端口（正式默认仅允许诊断端口 `48736`，且排除回环与 `169.254.0.0/16` 链路本地地址），防止恶意节点伪造或诱导客户端扫描任意地址。
  - 所有受保护接口均要求 `X-NG-Timestamp`（±60 秒窗口）与随机 `X-NG-Nonce`，服务端实施有界防重放与双层滑动限流：默认单主体 `120` 次/分（`NG_COORD_RATE_LIMIT_PER_MIN`）、单源 IP/反代 `360` 次/分（`NG_COORD_IP_RATE_LIMIT_PER_MIN`）。正常情况下单次合并同步（仅摘要每 2 秒 1 次、已直连每 6 秒 1 次）使同 IP 下完整一对仅消耗约 `60` 次/分（配对等待约 `120` 次/分），在长时稳定运行的同时保留滥用拦截。
- **单调撤销账本与日志脱敏**：
  - 持久撤销账本 `revoked-pairs.json` 是撤销的权威提交点：撤销必须先原子落盘 `revoked-pairs.json` 成功才视为生效，随即立即更新内存、拒绝旧凭据并刷新列表，再同步辅助快照 `pairs.json`（即使 `pairs.json` 瞬时被占用导致延后同步，撤销仍已持久生效并输出脱敏告警，重启后依然保持撤销）。
  - 撤销账本采用保守有界容量（上限 `4096` 条）并**永不静默淘汰**旧撤销记录：每个在用配对在创建前都会预留 1 个撤销名额（`已撤销账本数 + 当前活跃配对数 ≤ 4096`）；达到上限时拒绝新增邀请与新配对，确保现有配对随时可撤销且历史备份无法复活任何已撤销设备。如需彻底重置满额节点，请清空数据目录并重新生成管理员令牌与配对。
  - 服务端日志仅记录脱敏短 ID，不输出管理员令牌、一次性邀请、设备令牌或明文指标。
- **协调节点可见与不可见数据**：
  - **节点可见**：配对 ID、设备连接源 IP 与请求时间、令牌哈希、撤销状态、密文信封大小与收发频次。
  - **节点不可见**：端到端加密诊断摘要明文、候选地址明文、直连认证令牌、6 位核对码明文与远控软件内容。

---

## 2. 状态含义与判断边界

客户端明确区分以下三种连接状态（主区、状态栏与置顶小窗使用同一实时快照，避免切换期混显旧 RTT）：

| 状态 | 含义 | 是否展示直连 RTT / 双向缺包 |
| --- | --- | --- |
| **已直连** | 双方已建立真实认证 TLS + UDP 探针直连；协调节点仅辅助发现与租约保活 | 是（真实 UDP RTT 与双向缺包） |
| **仅摘要** | 直连不可达，正在通过协调节点交换端到端加密的固定字段诊断摘要，并后台自动重试直连 | **否**（严禁用协调节点延迟代替直连 RTT） |
| **未知** | 尚未建立直连且近期无有效对端加密摘要（例如独立监测、租约过期、对端离线或节点不可达） | **否** |

---

## 3. 方式一：Docker Compose 部署

部署文件位于仓库 [`deploy/coordinator/`](../deploy/coordinator/)。仓库已在 `.gitignore` 与 `.dockerignore` 中排除本地 `.env`、`secrets/`、`tls/` 及备份文件，请勿手动提交密钥。

### 3.1 构建镜像并准备目录权限、管理员令牌与 TLS 证书

```bash
cd deploy/coordinator
cp .env.example .env
mkdir -p secrets tls
sudo chown 10001:10001 secrets tls
sudo chmod 700 secrets tls
docker compose build
```

编辑 `.env`，填写对外可达的 HTTPS 地址（例如 `NG_COORD_PUBLIC_URL=https://coord.example.com:8443`）。容器内以非 root 用户 **UID/GID `10001:10001`** 运行，上述步骤已先配置好宿主机目录属主与权限（注意 `chown` 后后续 `chmod`/`cp` 均须使用 `sudo`）：

1. **生成管理员令牌**（不覆盖已有文件，自动以 `10001:10001` 与 `0600` 写入 `secrets/admin.token`）：

```bash
docker run --rm --user 10001:10001 \
  -v "$PWD/secrets:/out" \
  netguardian-coordinator:1.11.0 \
  init-admin --output /out/admin.token
```

2. **配置 TLS 证书**：
   - **推荐（公共 CA / Let's Encrypt）**：使用 `sudo` 将证书复制到 `deploy/coordinator/tls/` 并设置属主与权限：
     ```bash
     sudo cp /etc/letsencrypt/live/你的域名/fullchain.pem tls/fullchain.pem
     sudo cp /etc/letsencrypt/live/你的域名/privkey.pem tls/privkey.pem
     sudo chown 10001:10001 tls/fullchain.pem tls/privkey.pem
     sudo chmod 644 tls/fullchain.pem
     sudo chmod 600 tls/privkey.pem
     ```
     `.env` 中保持 `NG_COORD_PIN_CERT=false`、`NG_COORD_HEALTH_PIN=-`。健康检查会通过 `--connect-address 127.0.0.1:8443` 连接容器本机并按 `NG_COORD_PUBLIC_URL` 的域名校验公共 CA 证书。
   - **无域名 / 内网自签证书**：`tls/` 已归属 `10001:10001`，直接运行容器持久化输出证书与私钥并记录终端打印的 64 位 SHA-256 指纹：
     ```bash
     docker run --rm --user 10001:10001 \
       -v "$PWD/tls:/out" \
       netguardian-coordinator:1.11.0 \
       self-signed-cert --host coord.example.com \
       --cert /out/fullchain.pem --key /out/privkey.pem
     ```
     将 `.env` 中 `NG_COORD_PIN_CERT=true`、`NG_COORD_HEALTH_PIN=<终端输出的64位指纹>`。

### 3.2 启动与健康检查

确认 `secrets/admin.token`、`tls/fullchain.pem`、`tls/privkey.pem` 均已存在后再启动（避免 Docker 自动把缺失路径建为空目录）：

```bash
docker compose up -d
docker compose ps
docker compose logs --tail=50
```

在宿主机 Shell 手动核验时，先显式加载 `.env` 再引用变量：

```bash
set -a && source .env && set +a
docker compose exec coordinator dotnet /app/NetGuardian.Coordinator.dll health \
  --server "$NG_COORD_PUBLIC_URL" \
  --connect-address 127.0.0.1:8443 \
  --pin "${NG_COORD_HEALTH_PIN:--}"
```

---

## 4. 方式二：Linux systemd 部署

### 4.1 构建自包含原生发布产物

`netguardian-coordinator.service` 直接启动原生可执行文件 `NetGuardian.Coordinator`（与 `install-systemd.sh` 统一，拒绝仅 DLL 发布目录）：

```powershell
# Windows 开发机发布 Linux x64 自包含产物（目标机无需另装 .NET 运行时）
.\scripts\publish-coordinator.ps1 -Runtime linux-x64 -SelfContained
```

或在 Linux 构建机上执行：

```bash
dotnet publish src/NetGuardian.Coordinator/NetGuardian.Coordinator.csproj \
  -c Release -r linux-x64 --self-contained true -o dist/coordinator-linux-x64
```

### 4.2 安装并加固 systemd 服务

将 `dist/coordinator-linux-x64` 与 `deploy/coordinator/` 复制到 Linux 服务器后，先赋予脚本执行权限并用 `--dry-run` 预览，再正式安装：

```bash
chmod +x deploy/coordinator/install-systemd.sh

sudo ./deploy/coordinator/install-systemd.sh \
  --publish-dir ./coordinator-linux-x64 --version 1.11.0 --dry-run

sudo ./deploy/coordinator/install-systemd.sh \
  --publish-dir ./coordinator-linux-x64 --version 1.11.0
```

脚本会自动校验合法版本号与发布目录、创建 `netguardian-coord` 系统用户、使用 `mktemp -d` 创建无同秒冲突的版本目录、初始化 `/etc/netguardian-coordinator/admin.token`（`0640`）与 `coordinator.env`，并安装带 `ProtectSystem=strict`、`ProtectHome=true`、`NoNewPrivileges=true`、`MemoryMax=256M` 的 `netguardian-coordinator.service`。

随后将 TLS 证书放入 `/etc/netguardian-coordinator/tls/fullchain.pem`（`0644`）与 `privkey.pem`（`0640`，属组 `netguardian-coord`），编辑 `/etc/netguardian-coordinator/coordinator.env` 填写 `NG_COORD_PUBLIC_URL`，再启动并核验：

```bash
sudo systemctl start netguardian-coordinator
sudo systemctl status netguardian-coordinator
/opt/netguardian-coordinator/current/NetGuardian.Coordinator health \
  --server https://你的域名:8443
```

> 若使用本机 Nginx / Caddy 终结 HTTPS，可在 `coordinator.env` 设置 `NG_COORD_LISTEN=http://127.0.0.1:8443`、`NG_COORD_ALLOW_HTTP_LOOPBACK=true`，并将反代转发至 `http://127.0.0.1:8443`（透传 `Authorization`、`X-NG-Timestamp`、`X-NG-Nonce` 请求头）。

---

## 5. 生成短效邀请、配对与撤销

### 5.1 管理员生成短效邀请（默认 5 分钟有效）

- **Docker 环境**（先加载 `.env`）：
  ```bash
  set -a && source .env && set +a
  docker compose exec coordinator dotnet /app/NetGuardian.Coordinator.dll invite \
    --server "$NG_COORD_PUBLIC_URL" \
    --connect-address 127.0.0.1:8443 \
    --admin-token-file /etc/netguardian-coordinator/admin.token \
    --pin "${NG_COORD_HEALTH_PIN:--}" --ttl-seconds 300
  ```
- **Linux systemd 环境**：
  ```bash
  sudo /opt/netguardian-coordinator/current/NetGuardian.Coordinator invite \
    --server https://你的域名:8443 \
    --admin-token-file /etc/netguardian-coordinator/admin.token --ttl-seconds 300
  ```
- **Windows 管理端远程调用**：
  ```powershell
  .\scripts\coordinator-admin.ps1 invite --server https://你的域名:8443 --admin-token-file .\admin.token --ttl-seconds 300
  ```

### 5.2 两台电脑核对确认与自动重连

1. 通过私密渠道将输出的 `NG2/...` 一次性邀请发给两台待诊断电脑（切勿公开）。
2. 两台电脑均打开 NetGuardian「诊断 → 双端诊断」，在「加入」左侧输入框粘贴同一串 `NG2/...` 后点击 **加入**。
3. 两台电脑均加入后，界面会显示协调节点主机名与 **6 位数字核对码**。通过电话、语音或当面核对两端数字完全一致后，双方均点击 **数字一致**；若不一致立即点 **拒绝**（任一方拒绝或超时均不保存信任）。
4. 确认后设备自动保存到「已信任设备」（标有 `节点 · <名称> (<主机>)`）。后续任一端换网或断线时，无需再复制配对信息：
   - 双方在「已信任设备」选中对应条目点击 **重新连接**（或保持会话开启），待协调节点确认当前授权租约后自动交换端到端认证的候选地址并重试真实认证直连；
   - 若直连暂时不可达，自动降级为 **仅摘要** 模式交换端到端加密诊断摘要；直连恢复后自动切回 **已直连**。

### 5.3 撤销信任

- **客户端撤销**：断开当前连接后，在「已信任设备」选中该条目点击 **撤销信任**。客户端会**先可靠删除本机 DPAPI 信任记录**，再限时通知协调节点永久作废该配对；即使节点暂时离线或随后关闭窗口，本机撤销仍然生效。
- **管理员撤销**（`list-pairs` 自动分页查询全部记录）：
  ```bash
  NetGuardian.Coordinator list-pairs --server https://你的域名:8443 --admin-token-file /etc/netguardian-coordinator/admin.token
  NetGuardian.Coordinator revoke --server https://你的域名:8443 --admin-token-file /etc/netguardian-coordinator/admin.token --pair <配对ID>
  ```
  撤销后，该配对写入 `revoked-pairs.json` 单调账本，两端令牌立即失效，且无法在下次连接中借旧直连凭据绕过。

---

## 6. 升级与安全回滚流程

> **安全回滚红线**：无论 Docker 还是 systemd，**切勿用旧备份覆盖或删除 `revoked-pairs.json`**。保留最新 `revoked-pairs.json` 可保证已撤销配对绝不会被旧 `pairs.json` 备份静默复活。

### 6.1 Docker Compose 升级与回滚

1. **升级前备份 `pairs.json` 与 `revoked-pairs.json`（保留在仓库外或已被 `.gitignore` 忽略的位置）**：
   ```bash
   TS="$(date +%Y%m%d%H%M%S)"
   docker compose exec coordinator sh -c '[ -f /var/lib/netguardian-coordinator/pairs.json ] && cat /var/lib/netguardian-coordinator/pairs.json' > "pairs.backup.${TS}.json"
   docker compose exec coordinator sh -c '[ -f /var/lib/netguardian-coordinator/revoked-pairs.json ] && cat /var/lib/netguardian-coordinator/revoked-pairs.json' > "revoked-pairs.backup.${TS}.json"
   chmod 600 "pairs.backup.${TS}.json" "revoked-pairs.backup.${TS}.json"
   ```
2. **按运行中容器的实际镜像 ID 备份旧版本，并构建新版本**：
   ```bash
   # 直接按当前运行容器的镜像 ID 备份，避免依赖宿主机 Shell 环境变量或历史固定标签
   running_image="$(docker inspect --format '{{.Image}}' netguardian-coordinator)" || exit 1
   docker tag "$running_image" netguardian-coordinator:previous || exit 1
   # 若当前 Shell 曾导出过 NG_COORD_IMAGE_TAG，先取消导出，确保 .env 中的新标签生效
   unset NG_COORD_IMAGE_TAG
   # 在 .env 中将 NG_COORD_IMAGE_TAG 更新为目标版本（建议与 Directory.Build.props 一致）后再构建启动
   docker compose up -d --build
   docker compose ps
   ```
3. **验证**：加载 `.env` 后执行 `health` 与 `list-pairs` 确认服务健康且已有有效配对保留。
4. **回滚**：若新版本异常，先 `unset NG_COORD_IMAGE_TAG`，将备份镜像重新标记回目标回滚标签（例如 `docker tag netguardian-coordinator:previous netguardian-coordinator:<回滚版本>`，并将 `.env` 中的 `NG_COORD_IMAGE_TAG` 设为 `<回滚版本>` 或直接设为 `previous`），执行 `docker compose up -d --no-build` 并复核健康状态；仅在 `pairs.json` 损坏时才还原备份的 `pairs.json`，同时**保留数据卷中最新的 `revoked-pairs.json`**（仅在整卷丢失灾备重建时才同时恢复 `revoked-pairs.backup.*.json`）。

### 6.2 Linux systemd 升级与回滚

1. **升级前同时备份撤销账本，再运行升级脚本**（脚本会自动备份 `pairs.json` 并将旧版本保存为 `/opt/netguardian-coordinator/previous`）：
   ```bash
   if [ -f /var/lib/netguardian-coordinator/revoked-pairs.json ]; then
     sudo cp -a /var/lib/netguardian-coordinator/revoked-pairs.json \
       "/var/lib/netguardian-coordinator/revoked-pairs.json.bak-$(date -u +%Y%m%d%H%M%S)"
   fi
   sudo ./deploy/coordinator/install-systemd.sh \
     --publish-dir ./coordinator-linux-x64-new --version <新版本>
   ```
2. **验证**：检查 `systemctl status netguardian-coordinator`、`journalctl -u netguardian-coordinator -n 50` 以及 `health` 子命令返回 `ok`。
3. **回滚**（自动校验目标位于 `/opt/netguardian-coordinator/releases/` 且保留最新 `revoked-pairs.json`）：
   ```bash
   sudo ./deploy/coordinator/install-systemd.sh --rollback
   ```
   仅当 `pairs.json` 损坏且确需还原时，先 `sudo systemctl stop netguardian-coordinator`，将 `pairs.json.bak-<时间>` 还原为 `pairs.json`（保持 `0600` 与 `netguardian-coord:netguardian-coord`），**保持 `revoked-pairs.json` 不动**，再 `sudo systemctl start netguardian-coordinator` 并验证 `health` 与 `list-pairs`。
