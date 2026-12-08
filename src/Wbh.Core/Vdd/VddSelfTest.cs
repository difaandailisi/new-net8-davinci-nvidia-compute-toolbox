using System.Runtime.InteropServices;

namespace Wbh.Core.Vdd;

/// <summary>单项自检结果。</summary>
public sealed record CheckItem(string Name, bool Passed, string Expected, string Actual);

/// <summary>
/// 静态契约自检 —— 不需要驱动在场，用来证明"结构体对齐 / IOCTL 常量"在 C# 侧与 C 头文件一致。
///
/// 这是指令里"结构体对齐三个坑"的落地手段：与其反复试 IOCTL 等驱动报错，
/// 不如先用 sizeof/offsetof 把布局钉死。布局错了，后面所有调用都错位。
/// </summary>
public static class VddSelfTest
{
    public static IReadOnlyList<CheckItem> Run()
    {
        var items = new List<CheckItem>();

        // ---- ① IOCTL 控制码：与旧 zako-ctl.py 实算值、头文件 CTL_CODE 三方交叉 ----
        items.Add(Check("IOCTL_VDD_COMMAND == 0x0022A000",
            VddContract.IoctlVddCommand == 0x0022A000u,
            "0x0022A000", $"0x{VddContract.IoctlVddCommand:X8}"));

        items.Add(Check("IOCTL_VDD_PING == 0x00226004",
            VddContract.IoctlVddPing == 0x00226004u,
            "0x00226004", $"0x{VddContract.IoctlVddPing:X8}"));

        items.Add(Check("IOCTL_VDD_QUERY_FRAME_CHANNEL_CAPS == 0x00226008",
            VddContract.IoctlVddQueryFrameChannelCaps == 0x00226008u,
            "0x00226008", $"0x{VddContract.IoctlVddQueryFrameChannelCaps:X8}"));

        // 注：OPEN 的 access = FILE_READ_DATA|FILE_WRITE_DATA = 0x3 -> 3<<14 = 0xC000，
        // function 0x803<<2 = 0x200C；两者按位或时 0x200C 的 bit13(0x2000) 与 0xC000 不重叠，
        // 结果为 0xE00C，故完整控制码 = 0x22E00C。此值已用独立 Python 实现交叉核对。
        items.Add(Check("IOCTL_VDD_OPEN_FRAME_CHANNEL == 0x0022E00C",
            VddContract.IoctlVddOpenFrameChannel == 0x0022E00Cu,
            "0x0022E00C", $"0x{VddContract.IoctlVddOpenFrameChannel:X8}"));

        // ---- ② 结构体尺寸：头文件 static_assert(sizeof == 32) ----
        int size = Marshal.SizeOf<VddContract.VddFrameChannelCaps>();
        items.Add(Check("sizeof(VDD_FRAME_CHANNEL_CAPS) == 32",
            size == VddContract.VddFrameChannelCapsSize,
            VddContract.VddFrameChannelCapsSize.ToString(), size.ToString()));

        // ---- ③ 逐字段偏移：C 编译器在 x64 + Pack(8) 下的实际布局 ----
        // Size 0 / Version 4 / Flags 8 / MaxSharedSlots 12 / MetadataSize 16 / Reserved0 20 / Reserved1 24
        (string Field, int Expected)[] expect =
        {
            (nameof(VddContract.VddFrameChannelCaps.Size), 0),
            (nameof(VddContract.VddFrameChannelCaps.Version), 4),
            (nameof(VddContract.VddFrameChannelCaps.Flags), 8),
            (nameof(VddContract.VddFrameChannelCaps.MaxSharedSlots), 12),
            (nameof(VddContract.VddFrameChannelCaps.MetadataSize), 16),
            (nameof(VddContract.VddFrameChannelCaps.Reserved0), 20),
            (nameof(VddContract.VddFrameChannelCaps.Reserved1), 24),
        };

        foreach ((string field, int expected) in expect)
        {
            int actual = (int)Marshal.OffsetOf<VddContract.VddFrameChannelCaps>(field);
            items.Add(Check($"offsetof({field}) == {expected}", actual == expected,
                expected.ToString(), actual.ToString()));
        }

        // ---- ④ 契约常量：头文件 #define 原值 ----
        items.Add(Check("VDD_FRAME_CHANNEL_CAPS_VERSION == 1",
            VddContract.FrameChannelCapsVersion == 1u,
            "1", VddContract.FrameChannelCapsVersion.ToString()));

        items.Add(Check("VDD_FRAME_CHANNEL_MAX_SLOTS == 8",
            VddContract.FrameChannelMaxSlots == 8u,
            "8", VddContract.FrameChannelMaxSlots.ToString()));

        return items;
    }

    private static CheckItem Check(string name, bool passed, string expected, string actual)
        => new(name, passed, expected, actual);
}
