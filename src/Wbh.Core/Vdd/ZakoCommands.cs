using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;
using Wbh.Core.Native;

namespace Wbh.Core.Vdd;

/// <summary>一次写命令的结果。</summary>
public sealed class ZakoCommandResult
{
    public bool Success { get; init; }
    public string Command { get; init; } = "";
    public string DevicePath { get; init; } = "";
    public int Win32Error { get; init; }
    public string Message { get; init; } = "";
}

/// <summary>
/// ZakoVDD 写命令封装（IOCTL_VDD_COMMAND，UTF-16LE 命令串 + NUL）。
/// 协议来自 zako-ctl.py，IOCTL 常量来自 VddContract（唯一来源）。
///
/// 注意：写命令有副作用。调用方必须先过串流安全门，并且默认 DryRun。
/// </summary>
public static class ZakoCommands
{
    private static ZakoCommandResult Send(string command)
    {
        (List<string> paths, VddProbeStatus status, _) = ZakoVddControl.FindInterfacePaths();
        if (paths.Count == 0)
        {
            return new ZakoCommandResult
            {
                Success = false,
                Command = command,
                Message = $"找不到 Zako 控制接口（{status}）",
            };
        }

        int lastErr = 0;
        foreach (string path in paths)
        {
            using SafeFileHandle handle = ZakoVddControl.OpenDevice(path, out int openErr);
            if (handle.IsInvalid)
            {
                lastErr = openErr;
                continue;
            }

            // 与 zako-ctl.py 一致：(cmd + '\0').encode('utf-16-le')
            byte[] bytes = Encoding.Unicode.GetBytes(command + "\0");
            IntPtr inBuf = Marshal.AllocHGlobal(bytes.Length);
            try
            {
                Marshal.Copy(bytes, 0, inBuf, bytes.Length);

                bool ok = NativeMethods.DeviceIoControl(
                    handle,
                    VddContract.IoctlVddCommand,
                    inBuf, (uint)bytes.Length,
                    IntPtr.Zero, 0,
                    out _,
                    IntPtr.Zero);

                if (!ok)
                {
                    lastErr = Marshal.GetLastWin32Error();
                    continue;
                }

                return new ZakoCommandResult
                {
                    Success = true,
                    Command = command,
                    DevicePath = path,
                    Message = $"{command} 成功",
                };
            }
            finally
            {
                Marshal.FreeHGlobal(inBuf);
            }
        }

        return new ZakoCommandResult
        {
            Success = false,
            Command = command,
            Win32Error = lastErr,
            Message = lastErr == 5
                ? "CreateFile 被拒绝 err=5（需管理员）"
                : $"发送命令失败 err={lastErr}",
        };
    }

    public static ZakoCommandResult SetGpu(string gpuName) => Send($"SETGPU {gpuName}");
    public static ZakoCommandResult ReloadDriver() => Send("RELOAD_DRIVER");

    /// <summary>
    /// CREATEMONITOR：先做只读 PING 确认控制接口真的可用（长文本"先 is_usable 再发命令"纪律），
    /// 不可用就明确报错，不发命令到半死的设备上。
    /// 幂等：驱动侧对同名 monitor 重复创建当成功，这里不额外建第二块。
    /// </summary>
    public static ZakoCommandResult CreateMonitor()
    {
        VddProbeResult ping = ZakoVddControl.Ping();
        if (!ping.IsOk)
        {
            return new ZakoCommandResult
            {
                Success = false,
                Command = "CREATEMONITOR",
                Message = "创建前探活失败：" + ping.Message,
            };
        }
        return Send("CREATEMONITOR");
    }

    /// <summary>
    /// DESTROYMONITOR：幂等销毁——控制接口不存在（设备未装/已卸载）直接当成功，
    /// 绝不发命令（长文本"设备不在就返回成功"纪律）。
    /// 发完后等 500ms 让驱动异步卸载 monitor 完成，否则 WUDFHost.exe 可能崩（Sunshine 的经验）。
    /// </summary>
    public static ZakoCommandResult DestroyMonitor()
    {
        (List<string> paths, VddProbeStatus status, _) = ZakoVddControl.FindInterfacePaths();
        if (paths.Count == 0)
        {
            return new ZakoCommandResult
            {
                Success = true,
                Command = "DESTROYMONITOR",
                Message = $"控制接口不存在（{status}），无需销毁，按成功处理",
            };
        }

        ZakoCommandResult r = Send("DESTROYMONITOR");
        if (r.Success)
        {
            // 驱动异步卸载 monitor：立即做下一步（重启/切换）会让 WUDFHost 崩。
            System.Threading.Thread.Sleep(DestroySettleMs);
        }
        return r;
    }

    /// <summary>DESTROYMONITOR 后等待驱动卸载 monitor 的时间（Sunshine 经验值 500ms）。</summary>
    public const int DestroySettleMs = 500;

    /// <summary>
    /// 绑卡出屏三步：SETGPU → RELOAD_DRIVER → CREATEMONITOR。
    /// 三步必须齐全：RELOAD_DRIVER 会清掉旧 monitor，只做前两步等于没出屏
    /// （这是旧选项 9 报"自动配屏失败"的直接原因）。
    /// 每步先 PING 判可用，失败即停，不把半死状态当成功。
    /// </summary>
    public static (bool Ok, List<ZakoCommandResult> Steps) BindAndCreate(string gpuName)
    {
        var steps = new List<ZakoCommandResult>();

        VddProbeResult ping = ZakoVddControl.Ping();
        if (!ping.IsOk)
        {
            steps.Add(new ZakoCommandResult
            {
                Success = false,
                Command = "SETGPU",
                Message = "绑卡前探活失败：" + ping.Message,
            });
            return (false, steps);
        }

        steps.Add(SetGpu(gpuName));
        if (!steps[^1].Success) return (false, steps);

        steps.Add(ReloadDriver());
        if (!steps[^1].Success) return (false, steps);

        steps.Add(CreateMonitor());
        return (steps[^1].Success, steps);
    }
}
