namespace PS7ScriptDesk.HexEditor;

/// <summary>Optional text layout hints supplied by the host; the component does not perform encoding detection.</summary>
public sealed record HexTextLayoutOptions(bool IsLineAware, string? EncodingName = null, string? Endianness = null);