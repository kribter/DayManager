# DayManager · 开放扩展目录规范（`PLUGIN_SPEC` v1）

> 供人工开发者、软件内 AI 及外部编程 Agent（Cursor / Claude Code / Antigravity）按统一标准编写 DayManager 扩展。

---

## 1. 标准单目录结构

每个扩展独立存放于 `plugins/<plugin-id>/` 目录，与主程序零编译依赖，删除目录即完全卸载：

```text
plugins/<plugin-id>/
  plugin.json          # 必填：元信息、人话权限声明、工具清单与可选预检钩子
  main.py / index.js   # 入口脚本或可执行文件（由 plugin.json 的 command/args 指定）
```

## 2. `plugin.json` 字段契约

```json
{
  "id": "bupt-yunyou",
  "name": "北邮云邮作业（只读）",
  "version": "1.0.0",
  "tier": "L1",
  "runtime": "python",
  "run_location": "local",
  "command": "python",
  "args": ["main.py"],
  "timeout_seconds": 30,
  "permissions": {
    "network_domains": ["ucloud.bupt.edu.cn"],
    "core_data_read": [],
    "core_data_write": [],
    "requires_credentials": ["BUPT_USERNAME", "BUPT_PASSWORD"]
  },
  "tools": [
    {
      "name": "bupt_yunyou_list_homeworks",
      "description": "只读查询北邮云邮未交作业与截止时间",
      "access": "read",
      "parameters_schema": "{ mock?: boolean }"
    }
  ],
  "precheck": {
    "tool_name": "bupt_yunyou_list_homeworks",
    "interval_minutes": 60,
    "fact_key_field": "id"
  }
}
```

- `tier`：`"L1"`（工具/触发扩展） | `"L2"`（Phase 4 独立模块预留） | `"L3"`（外观主题包）
- `runtime`：`"mcp_stdio"` | `"python"` | `"node"` | `"cli"`
- `run_location`：`"local"` | `"cloud"`
- `permissions`：必须显式声明联网域名、核心数据读写范围与独立凭据键名；**版本升级新增权限时宿主会自动停用并要求重新审查**。

## 3. 运行时通信协议

### 3.1 Python / Node / CLI（`stdin/stdout` JSON）
- 宿主在调用进程时：
  - 将用户填写的独立凭据仅通过子进程环境变量注入（**绝不进聊天记录、Prompt 或普通日志**）；
  - 向 `stdin` 写入单行 JSON：`{"tool":"<tool_name>","args":{...},"dry_run":false}`；
- 扩展向 `stdout` 输出单行 JSON：
  - 成功：`{"ok":true,"items":[...],"summary":"..."}`
  - 鉴权失效：`{"ok":false,"auth_expired":true,"error":"登录已过期"}`
  - 其他失败：`{"ok":false,"error":"失败原因"}`

### 3.2 MCP (`mcp_stdio`)
- 遵循标准 Model Context Protocol JSON-RPC 2.0 `stdio` 协议（`initialize` → `tools/call`）。

## 4. L2 扩展规范（对齐 MCP Apps）

### 4.1 形态 A · 声明式 JSON 交互卡片
L1/L2 工具返回 JSON 中可附带 `card` 字段（`title`、`subtitle`、`rows[{label,value}]`、`tags[]`、`actions[{label,action_type,payload}]`），由主程序用原生控件渲染，零脚本注入风险。

### 4.2 形态 B · WebView 独立模块页
在 `plugin.json` 中设 `"tier": "L2"` 并声明 `ui`：
```json
"ui": {
  "entry": "ui/index.html",
  "nav_title": "极简课表",
  "icon": "📅"
}
```
页面内通过宿主注入的 `window.dayManager.call(method, params)`（JSON-RPC 2.0 `postMessage` Bridge）调用核心 API：
- `theme.current`（读取当前 L3 主题主色）
- `items.list` / `items.create`（需声明 `core_data_read/write: ["items"]`，写入自动进 `action_logs` 支持整批撤回）
- `memories.list`（需声明 `core_data_read: ["memories"]`）
- `footprints.list` / `footprints.add`（需声明 `core_data_read/write: ["achievements"]`）
- `plugin.invoke_tool`（调用本扩展自身声明的 L1 工具）

预览模式（`[预览界面]`）下宿主强制拦截一切核心写方法；WebView 启用严格 CSP，仅放行自身资源与 `network_domains[]` 白名单。

## 5. 外部编程 Agent 投放通道（`plugins/.inbox/`）

使用 Cursor / Claude Code / Antigravity 为 DayManager 开发扩展时：
1. 按本规范将完整扩展目录放入 `plugins/.inbox/<plugin-id>/`；
2. 可选先调 `POST /api/plugins/validate` 做 Schema 校验与隔离试跑；
3. 在软件「扩展」页点 **`[扫描外部草稿]`** → 审查权限与 L2 `[预览界面]` → 点 **`[安装并启用]`** 生效（未人工点头前绝不会自动挂载）。

## 6. 安全与 L4 禁区底线

- 任何扩展均不得声明或调用第 4 层安全底线操作（修改人设、修改权限级别、绕过高影响确认、删改 `action_logs`）；
- 扩展经授权写入核心数据时，必须记录到 `ActionLogRepository`（来源 `plugin:<id>`）并支持整批 `[撤回]`；
- 调用 `POST /api/plugins/validate` 可在安装前完成 Schema 校验、L4 禁区检查与超时隔离试跑。
