namespace PS7ScriptDesk.Shell.Features.WorkspaceProperties;

public readonly record struct UnixPermissionMode(bool OwnerRead, bool OwnerWrite, bool OwnerExecute,
    bool GroupRead, bool GroupWrite, bool GroupExecute, bool OtherRead, bool OtherWrite, bool OtherExecute)
{
    public const int OrdinaryMask = 0x1ff;
    public const int SpecialMask = 0xe00;

    public static UnixPermissionMode FromMode(int mode) => new(
        Has(mode, 0x100), Has(mode, 0x80), Has(mode, 0x40),
        Has(mode, 0x20), Has(mode, 0x10), Has(mode, 0x8),
        Has(mode, 0x4), Has(mode, 0x2), Has(mode, 0x1));

    public int ApplyTo(int existingMode)
    {
        var ordinary =
            (OwnerRead ? 0x100 : 0) | (OwnerWrite ? 0x80 : 0) | (OwnerExecute ? 0x40 : 0) |
            (GroupRead ? 0x20 : 0) | (GroupWrite ? 0x10 : 0) | (GroupExecute ? 0x8 : 0) |
            (OtherRead ? 0x4 : 0) | (OtherWrite ? 0x2 : 0) | (OtherExecute ? 0x1 : 0);
        return (existingMode & ~OrdinaryMask) | ordinary;
    }

    public string ToOctalString(int existingMode) => Convert.ToString(ApplyTo(existingMode), 8).PadLeft(3, '0');

    public static int ParseOctal(string value) => Convert.ToInt32(value, 8);

    private static bool Has(int mode, int bit) => (mode & bit) != 0;
}
