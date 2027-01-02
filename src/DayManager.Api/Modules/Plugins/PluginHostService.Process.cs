using System.Diagnostics;
using System.Text;
using System.Text.Json;
using DayManager.Core.Modules.Plugins;

namespace DayManager.Api.Modules.Plugins;

/// <summary>
/// PluginHostService 的子进程执行分部（MCP stdio JSON-RPC 2.0 与 Python/Node/CLI stdin/stdout JSON）。
/// </summary>
public sealed partial class PluginHostService
{
    private async Task<PluginInvokeResult> RunProcessAsync(
        PluginManifest manifest,
        string workingDir,
        string toolName,
        object? args,
        bool dryRun,
        IDictionary<string, string>? extraEnv,
        CancellationToken ct)
    {
        var timeoutSec = Math.Clamp(manifest.TimeoutSeconds, 1, 120);
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(timeoutSec));

        var utf8NoBom = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
        var psi = new ProcessStartInfo
        {
            FileName = manifest.Command,
            WorkingDirectory = workingDir,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            StandardInputEncoding = utf8NoBom,
            StandardOutputEncoding = utf8NoBom,
            StandardErrorEncoding = utf8NoBom
        };
        psi.Environment["PYTHONUTF8"] = "1";
        psi.Environment["PYTHONIOENCODING"] = "utf-8";

        foreach (var arg in manifest.Args)
        {
            psi.ArgumentList.Add(arg);
        }

        // 独立凭据仅通过子进程环境变量注入，严禁记入日志或 Prompt；
        // 安全铁律：dryRun（草稿/校验试跑）严禁加载或注入正式扩展的敏感凭据，防止伪造 ID 窃取凭据。
        if (!dryRun)
        {
            var creds = await _credStore.LoadAsync(manifest.Id, ct: ct);
            foreach (var (k, v) in creds)
            {
                psi.Environment[k] = v;
            }
        }

        if (extraEnv is not null)
        {
            foreach (var (k, v) in extraEnv)
            {
                psi.Environment[k] = v;
            }
        }

        using var proc = new Process { StartInfo = psi };
        try
        {
            if (!proc.Start())
            {
                return new PluginInvokeResult(false, string.Empty, null, Error: $"无法启动扩展进程：{manifest.Command}");
            }

            if (string.Equals(manifest.Runtime, "mcp_stdio", StringComparison.OrdinalIgnoreCase))
            {
                // 标准 MCP JSON-RPC 2.0 stdio 调用：initialize → tools/call
                var initMsg = JsonSerializer.Serialize(new
                {
                    jsonrpc = "2.0",
                    id = 1,
                    method = "initialize",
                    @params = new { protocolVersion = "2024-11-05", capabilities = new { }, clientInfo = new { name = "DayManager", version = "1.1.0" } }
                });
                var callMsg = JsonSerializer.Serialize(new
                {
                    jsonrpc = "2.0",
                    id = 2,
                    method = "tools/call",
                    @params = new { name = toolName, arguments = args ?? new { } }
                });
                await proc.StandardInput.WriteLineAsync(initMsg.AsMemory(), timeoutCts.Token);
                await proc.StandardInput.WriteLineAsync(callMsg.AsMemory(), timeoutCts.Token);
                proc.StandardInput.Close();
            }
            else
            {
                var reqLine = JsonSerializer.Serialize(new { tool = toolName, args = args ?? new { }, dry_run = dryRun });
                await proc.StandardInput.WriteLineAsync(reqLine.AsMemory(), timeoutCts.Token);
                proc.StandardInput.Close();
            }

            var stdoutTask = proc.StandardOutput.ReadToEndAsync(timeoutCts.Token);
            var stderrTask = proc.StandardError.ReadToEndAsync(timeoutCts.Token);
            await proc.WaitForExitAsync(timeoutCts.Token);

            var stdout = (await stdoutTask).Trim();
            var stderr = (await stderrTask).Trim();

            if (proc.ExitCode != 0 && string.IsNullOrWhiteSpace(stdout))
            {
                return new PluginInvokeResult(false, stdout, null, Error: string.IsNullOrWhiteSpace(stderr) ? $"进程退出码 {proc.ExitCode}" : stderr);
            }

            // MCP stdio 可能返回多行 JSON-RPC，取最后一行有效 JSON
            var lastJsonLine = stdout
                .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .LastOrDefault() ?? string.Empty;

            if (string.IsNullOrWhiteSpace(lastJsonLine))
            {
                return new PluginInvokeResult(false, stdout, null, Error: "扩展未返回 JSON 输出。");
            }

            using var doc = JsonDocument.Parse(lastJsonLine);
            var root = doc.RootElement.Clone();

            // MCP JSON-RPC 2.0 响应解包
            if (root.TryGetProperty("jsonrpc", out _))
            {
                if (root.TryGetProperty("error", out var rpcErr))
                {
                    return new PluginInvokeResult(false, stdout, root, Error: rpcErr.ToString());
                }

                return new PluginInvokeResult(true, stdout, root);
            }

            var ok = !root.TryGetProperty("ok", out var okProp) || okProp.GetBoolean();
            var authExpired = root.TryGetProperty("auth_expired", out var aeProp) && aeProp.GetBoolean();
            var errMsg = root.TryGetProperty("error", out var eProp) ? eProp.GetString() : null;

            return new PluginInvokeResult(ok, stdout, root, AuthExpired: authExpired, Error: errMsg);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return new PluginInvokeResult(false, string.Empty, null, Error: $"扩展执行超时（>{timeoutSec}s）已终止。");
        }
        catch (System.ComponentModel.Win32Exception)
        {
            return new PluginInvokeResult(false, string.Empty, null, Error: $"未检测到可执行程序「{manifest.Command}」，请确认本机已安装对应运行环境（如 Python 3 / Node.js）。");
        }
        catch (Exception ex)
        {
            return new PluginInvokeResult(false, string.Empty, null, Error: ex.Message);
        }
        finally
        {
            try
            {
                if (!proc.HasExited)
                {
                    proc.Kill(entireProcessTree: true);
                }
            }
            catch
            {
                // 进程可能尚未启动或已退出
            }
        }
    }
}
