# Contributing to NginxSharp

感谢参与 NginxSharp。请先阅读 `AGENTS.md`、`docs/ARCHITECTURE.md`、`docs/ROADMAP.md` 和 `docs/OPERATIONS.md`。

## 开发环境

- .NET SDK `11.0.101`，由 `global.json` 固定
- PowerShell、Git
- 熟悉 nginx 配置语义、C# 和 ASP.NET Core/Kestrel

## 工作流

1. 从 `main` 创建主题分支。
2. 在改动前确认问题范围和现有行为。
3. 新指令必须同时更新 `DirectiveRegistry`、编译路径和测试。
4. 保持配置错误消息的 nginx 风格，并保留跨平台行为。
5. 提交前运行 `dotnet build` 和 `dotnet test`。
6. Pull request 使用模板，说明行为变化、测试命令和兼容性影响。

## 代码约定

- 遵守 nullable、分析器和警告即错误设置。
- 源码使用 CRLF；不要提交 `bin/`、`obj/`、日志、私钥或本地配置。
- 正则必须使用 `NginxRegex.Create`。
- 集成测试的 HTTP 客户端必须设置 `UseProxy = false`。
- 不为无关问题扩大改动范围。

## Commit 和 Pull Request

提交信息使用简洁的祈使句，例如 `Add proxy timeout validation`。PR 应包含：

- 目的和背景
- 关键实现或配置语义
- 验证命令及结果
- 对文档、兼容性、性能或安全性的影响

## 报告问题

请使用 issue 模板，附上最小可复现配置、完整命令、SDK/OS 版本、期望与实际结果，以及已脱敏的日志。安全问题不要公开提交，请按 `SECURITY.md` 联系维护者。
