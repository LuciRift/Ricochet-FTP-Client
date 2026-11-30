using Ricochet.Ftp.Views.Controls;

namespace Ricochet.Ftp.Design;

/// <summary>Turns a view model's plain string into a notice kind, so view
/// models don't reference controls.</summary>
public static class Kinds
{
    public static NoticeKind Notice(string? kind) => kind switch
    {
        "Bad" or "bad" => NoticeKind.Bad,
        "Warn" or "warn" => NoticeKind.Warn,
        _ => NoticeKind.Info,
    };

    public static NoticeKind Result(bool ok) => ok ? NoticeKind.Info : NoticeKind.Bad;
}
