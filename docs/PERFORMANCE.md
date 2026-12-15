# 性能与基准测试

仓库提供 `benchmarks/compare.ps1`，用于在 Windows 上用 k6 对比 nginx 与 NginxSharp Native AOT 包。它会交替运行两者，覆盖短响应、1 KiB/64 KiB 静态文件和不同并发度，并记录 RPS、P95/P99、吞吐、CPU/请求和内存。

## 准备

- PowerShell 7.2+
- k6 在 `PATH` 中
- 已发布的 `artifacts/nginxsharp-win-x64-aot.zip`
- nginx 可执行文件（默认从 `nginx.exe` 查找）

## 运行

```powershell
pwsh benchmarks\compare.ps1 -Nginx C:\tools\nginx\nginx.exe -Seconds 10 -Rounds 2
```

结果写入 `artifacts/bench-<timestamp>/results.csv`。不要把 benchmark 结果当成跨机器的绝对指标；比较时使用同一机器、同一版本、同一 CPU 亲和性和同一轮次顺序。`-SixteenCores` 用于多进程/高并发对比，但需要 CPU 0–23 可用。

基准测试不是 CI 门禁，因为它依赖外部 nginx、k6、Native AOT 工具链和目标操作系统。发布前仍应运行：

```powershell
dotnet build --configuration Release
dotnet test --configuration Release --no-build
```

## 跨平台热路径基线

使用 PowerShell 7.2+ 在 Windows、Linux 或 macOS 上运行同一条分配基线。脚本记录提交、运行时、架构和耗时，并将测试输出与元数据保存到 `artifacts/baseline`；它不把不同机器的绝对分配数作为 CI 门禁。

```powershell
pwsh benchmarks\baseline.ps1 -Configuration Release
```

基线测试覆盖多片段 `ComplexValue` 求值：常见短值使用栈上的临时缓冲，只保留最终结果字符串；超过缓冲区的值安全回退到 `StringBuilder`。跨平台比较时应固定 SDK、Configuration、CPU 状态和提交版本。

剩余性能待办：静态正则源生成评估和增量重载。