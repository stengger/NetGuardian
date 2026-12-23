#!/usr/bin/env bash
set -euo pipefail

# NetGuardian 自建协调节点 Linux systemd 部署、升级与回滚脚本
# 要求使用自包含原生发布目录（包含 NetGuardian.Coordinator 可执行文件），与 netguardian-coordinator.service 一致。
# 用法：
#   部署/升级：sudo ./install-systemd.sh --publish-dir ./coordinator-linux-x64 --version 1.11.0 [--dry-run]
#   回滚：     sudo ./install-systemd.sh --rollback [--dry-run]

SERVICE_NAME="netguardian-coordinator"
SERVICE_USER="netguardian-coord"
INSTALL_ROOT="/opt/netguardian-coordinator"
RELEASES_ROOT="${INSTALL_ROOT}/releases"
CONFIG_DIR="/etc/netguardian-coordinator"
DATA_DIR="/var/lib/netguardian-coordinator"
UNIT_DEST="/etc/systemd/system/${SERVICE_NAME}.service"
SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"

PUBLISH_DIR=""
VERSION=""
ROLLBACK=false
DRY_RUN=false

usage() {
  cat <<'EOF'
NetGuardian 协调节点 Linux systemd 部署与回滚脚本

用法：
  sudo ./install-systemd.sh --publish-dir <自包含发布目录> --version <版本号> [--dry-run]
  sudo ./install-systemd.sh --rollback [--dry-run]

选项：
  --publish-dir <路径>  包含原生可执行文件 NetGuardian.Coordinator 的发布目录（如 -r linux-x64 --self-contained true）
  --version <版本>      合法版本号（如 1.11.0），用于版本目录与回滚切换
  --rollback            切回上一次保存的 previous 版本并重启服务（保留最新撤销账本 revoked-pairs.json）
  --dry-run             仅打印将执行的关键步骤，不修改系统文件或服务
EOF
}

while [[ $# -gt 0 ]]; do
  case "$1" in
    --publish-dir) PUBLISH_DIR="$2"; shift 2 ;;
    --version) VERSION="$2"; shift 2 ;;
    --rollback) ROLLBACK=true; shift ;;
    --dry-run) DRY_RUN=true; shift ;;
    -h|--help) usage; exit 0 ;;
    *) echo "未知参数：$1" >&2; usage; exit 1 ;;
  esac
done

run() {
  if [[ "$DRY_RUN" == "true" ]]; then
    echo "[DRY-RUN] $*"
  else
    "$@"
  fi
}

if [[ "$DRY_RUN" == "false" && "$(id -u)" -ne 0 ]]; then
  echo "错误：安装或回滚 systemd 服务需要 root 权限（可使用 --dry-run 预览）。" >&2
  exit 1
fi

if [[ "$ROLLBACK" == "true" ]]; then
  PREV_LINK="${INSTALL_ROOT}/previous"
  CURR_LINK="${INSTALL_ROOT}/current"
  if [[ ! -L "$PREV_LINK" ]]; then
    echo "错误：未找到可回滚的上一个版本链接：${PREV_LINK}" >&2
    exit 1
  fi
  TARGET="$(readlink -f "$PREV_LINK")"
  ALLOWED_PREFIX="$(readlink -m "$RELEASES_ROOT")/"
  if [[ "$TARGET" != "${ALLOWED_PREFIX}"* || ! -f "${TARGET}/NetGuardian.Coordinator" ]]; then
    echo "错误：回滚目标越界或缺少原生可执行文件：${TARGET}" >&2
    exit 1
  fi
  echo "准备回滚至：${TARGET}（注意：${DATA_DIR}/revoked-pairs.json 保持最新，不会恢复已撤销配对）"
  run systemctl stop "$SERVICE_NAME" || true
  run ln -sfn "$TARGET" "$CURR_LINK"
  run systemctl daemon-reload
  run systemctl start "$SERVICE_NAME"
  run systemctl is-active --quiet "$SERVICE_NAME"
  echo "回滚完成并已启动 ${SERVICE_NAME}。请使用 health 子命令核验 HTTPS 健康接口。"
  exit 0
fi

if [[ -z "$PUBLISH_DIR" || -z "$VERSION" ]]; then
  echo "错误：部署或升级必须指定 --publish-dir 与 --version。" >&2
  usage
  exit 1
fi

if [[ ! "$VERSION" =~ ^[0-9]+\.[0-9]+\.[0-9]+([.-][0-9A-Za-z]+)*$ ]]; then
  echo "错误：版本号格式不合法（仅允许数字、点、短横线与字母）：${VERSION}" >&2
  exit 1
fi

if [[ ! -d "$PUBLISH_DIR" ]]; then
  echo "错误：发布目录不存在：${PUBLISH_DIR}" >&2
  exit 1
fi

if [[ ! -f "${PUBLISH_DIR}/NetGuardian.Coordinator" ]]; then
  echo "错误：发布目录缺少原生可执行文件 NetGuardian.Coordinator（systemd 单元不直接接受仅 DLL 发布）。" >&2
  echo "请使用：dotnet publish src/NetGuardian.Coordinator/NetGuardian.Coordinator.csproj -c Release -r linux-x64 --self-contained true" >&2
  exit 1
fi

if ! id -u "$SERVICE_USER" >/dev/null 2>&1; then
  run useradd --system --no-create-home --shell /usr/sbin/nologin "$SERVICE_USER"
fi

run install -d -m 0755 "$RELEASES_ROOT"
run install -d -m 0750 -o root -g "$SERVICE_USER" "$CONFIG_DIR" "${CONFIG_DIR}/tls"
run install -d -m 0700 -o "$SERVICE_USER" -g "$SERVICE_USER" "$DATA_DIR"

STAMP="$(date -u +%Y%m%d%H%M%S)"
if [[ "$DRY_RUN" == "true" ]]; then
  RELEASE_DIR="${RELEASES_ROOT}/${VERSION}-${STAMP}-dryrun"
  echo "[DRY-RUN] 创建唯一版本目录 ${RELEASE_DIR}"
else
  RELEASE_DIR="$(mktemp -d "${RELEASES_ROOT}/${VERSION}-${STAMP}-XXXXXX")"
fi

if [[ -f "${DATA_DIR}/pairs.json" ]]; then
  BACKUP_FILE="${DATA_DIR}/pairs.json.bak-${STAMP}"
  run cp -a "${DATA_DIR}/pairs.json" "$BACKUP_FILE"
  echo "已备份现有设备配对数据至：${BACKUP_FILE}（回滚时请保留最新 revoked-pairs.json）"
fi

run cp -a "${PUBLISH_DIR}/." "$RELEASE_DIR/"
run chown -R root:"$SERVICE_USER" "$RELEASE_DIR"
run chmod -R u=rwX,g=rX,o= "$RELEASE_DIR"
run chmod 0750 "${RELEASE_DIR}/NetGuardian.Coordinator"

if [[ ! -f "${CONFIG_DIR}/coordinator.env" ]]; then
  run install -m 0640 -o root -g "$SERVICE_USER" "${SCRIPT_DIR}/coordinator.env.example" "${CONFIG_DIR}/coordinator.env"
  echo "已创建示例环境文件：${CONFIG_DIR}/coordinator.env（启动前请修改 NG_COORD_PUBLIC_URL 并配置证书与令牌）"
fi

if [[ ! -f "${CONFIG_DIR}/admin.token" ]]; then
  if [[ "$DRY_RUN" == "true" ]]; then
    echo "[DRY-RUN] 生成管理员令牌 ${CONFIG_DIR}/admin.token"
  else
    "${RELEASE_DIR}/NetGuardian.Coordinator" init-admin --output "${CONFIG_DIR}/admin.token"
    chown root:"$SERVICE_USER" "${CONFIG_DIR}/admin.token"
    chmod 0640 "${CONFIG_DIR}/admin.token"
  fi
fi

if [[ -L "${INSTALL_ROOT}/current" ]]; then
  OLD_TARGET="$(readlink -f "${INSTALL_ROOT}/current")"
  ALLOWED_PREFIX="$(readlink -m "$RELEASES_ROOT")/"
  if [[ "$OLD_TARGET" == "${ALLOWED_PREFIX}"* ]]; then
    run ln -sfn "$OLD_TARGET" "${INSTALL_ROOT}/previous"
  fi
fi
run ln -sfn "$RELEASE_DIR" "${INSTALL_ROOT}/current"
run install -m 0644 "${SCRIPT_DIR}/netguardian-coordinator.service" "$UNIT_DEST"
run systemctl daemon-reload
run systemctl enable "$SERVICE_NAME"

if [[ -f "${CONFIG_DIR}/tls/fullchain.pem" && -f "${CONFIG_DIR}/tls/privkey.pem" ]] || grep -q '^NG_COORD_ALLOW_HTTP_LOOPBACK=true' "${CONFIG_DIR}/coordinator.env" 2>/dev/null; then
  run systemctl restart "$SERVICE_NAME"
  run systemctl is-active --quiet "$SERVICE_NAME"
  echo "部署/升级完成，${SERVICE_NAME} 已运行。"
else
  echo "程序与 systemd 单元已安装，但尚未检测到 TLS 证书。请配置证书与 ${CONFIG_DIR}/coordinator.env 后执行："
  echo "  sudo systemctl start ${SERVICE_NAME}"
fi
