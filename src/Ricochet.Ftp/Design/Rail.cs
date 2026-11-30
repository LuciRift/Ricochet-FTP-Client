namespace Ricochet.Ftp.Design;

/// <summary>What a screen reader hears for a rail item with a count.</summary>
public static class Rail
{
    public static string Name(string text, int count) =>
        count > 0 ? $"{text}, {count} active" : text;
}
