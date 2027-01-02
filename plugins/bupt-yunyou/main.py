#!/usr/bin/env python3
"""
DayManager 首个标杆 L1 扩展：北邮云邮作业只读查询（plugins/bupt-yunyou/）。
- 严格只读：仅查询未交作业列表与截止时间，绝不提供提交或删除接口；
- 独立凭据仅通过环境变量 BUPT_USERNAME / BUPT_PASSWORD 注入；
- 支持 dry_run 自检与 BUPT_YUNYOU_MOCK=1 离线冒烟模式。
"""
import json
import os
import sys


def main() -> None:
    raw = sys.stdin.read().strip()
    try:
        req = json.loads(raw) if raw else {}
    except Exception as exc:
        print(json.dumps({"ok": False, "error": f"输入 JSON 解析失败: {exc}"}, ensure_ascii=False))
        return

    tool = req.get("tool", "")
    args = req.get("args") or {}
    dry_run = bool(req.get("dry_run", False))

    if tool != "bupt_yunyou_list_homeworks":
        print(json.dumps({"ok": False, "error": f"未知工具: {tool}"}, ensure_ascii=False))
        return

    if dry_run:
        print(json.dumps({
            "ok": True,
            "summary": "北邮云邮只读扩展自检通过（只读查询未交作业，无写入能力）。",
            "items": []
        }, ensure_ascii=False))
        return

    if os.environ.get("BUPT_YUNYOU_MOCK_AUTH_EXPIRED") == "1":
        print(json.dumps({
            "ok": False,
            "auth_expired": True,
            "error": "北邮云邮登录会话已过期，请重新填写凭据。"
        }, ensure_ascii=False))
        return

    if os.environ.get("BUPT_YUNYOU_MOCK_ERROR") == "1":
        print(json.dumps({
            "ok": False,
            "error": "云邮服务暂时不可达（模拟网络异常）。"
        }, ensure_ascii=False))
        return

    if os.environ.get("BUPT_YUNYOU_MOCK") == "1" or args.get("mock") is True:
        items = [
            {
                "id": "bupt-hw-202701-01",
                "course": "计算机网络",
                "title": "实验三：TCP 拥塞控制仿真报告",
                "deadline": "2027-01-05 23:59"
            },
            {
                "id": "bupt-hw-202701-02",
                "course": "数据库系统原理",
                "title": "第四章关系代数与 SQL 优化习题",
                "deadline": "2027-01-07 20:00"
            }
        ]
        print(json.dumps({
            "ok": True,
            "summary": f"查到 {len(items)} 项未交作业。",
            "items": items
        }, ensure_ascii=False))
        return

    username = os.environ.get("BUPT_USERNAME", "").strip()
    password = os.environ.get("BUPT_PASSWORD", "").strip()
    if not username or not password:
        print(json.dumps({
            "ok": False,
            "auth_expired": True,
            "error": "尚未配置北邮云邮独立凭据（BUPT_USERNAME / BUPT_PASSWORD），请在扩展设置中填写。"
        }, ensure_ascii=False))
        return

    api_url = os.environ.get("BUPT_API_URL", "").strip()
    cookie = os.environ.get("BUPT_COOKIE", "").strip()
    if api_url:
        import urllib.request
        import urllib.error
        try:
            headers = {"User-Agent": "DayManager-Plugin/1.0"}
            if cookie:
                headers["Cookie"] = cookie
            http_req = urllib.request.Request(api_url, headers=headers, method="GET")
            with urllib.request.urlopen(http_req, timeout=15) as resp:
                data = json.loads(resp.read().decode("utf-8", errors="replace"))
            items = data if isinstance(data, list) else (data.get("items") or data.get("data") or [])
            print(json.dumps({
                "ok": True,
                "summary": f"已从云邮接口同步 {len(items)} 项作业（只读）。",
                "items": items
            }, ensure_ascii=False))
            return
        except urllib.error.HTTPError as exc:
            if exc.code in (401, 403):
                print(json.dumps({
                    "ok": False,
                    "auth_expired": True,
                    "error": f"云邮登录态已过期（HTTP {exc.code}），请重新更新凭据。"
                }, ensure_ascii=False))
                return
            print(json.dumps({"ok": False, "error": f"云邮接口返回 HTTP {exc.code}"}, ensure_ascii=False))
            return
        except Exception as exc:
            print(json.dumps({"ok": False, "error": f"无法连接云邮接口：{exc}"}, ensure_ascii=False))
            return

    # 真实校园网环境下的只读查询入口（未配置 BUPT_API_URL 时返回诚实连接提示）
    print(json.dumps({
        "ok": False,
        "error": "当前未配置云邮接口地址或未接入北邮校园网，请在扩展凭据中补充 BUPT_API_URL / BUPT_COOKIE 或在校园网下重试。"
    }, ensure_ascii=False))


if __name__ == "__main__":
    main()
