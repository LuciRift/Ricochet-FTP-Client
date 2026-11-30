// IconRender: rasterise an SVG to a square PNG with Svg.Skia + SkiaSharp.
// Usage: IconRender <input.svg> <size> <output.png> [<input.svg> <size> <output.png> ...]
using SkiaSharp;
using Svg.Skia;

if (args.Length == 0 || args.Length % 3 != 0)
{
    Console.Error.WriteLine("Usage: IconRender <input.svg> <size> <output.png> [...more triples]");
    return 1;
}

for (var i = 0; i < args.Length; i += 3)
{
    var input = args[i];
    var size = int.Parse(args[i + 1]);
    var output = args[i + 2];

    using var svg = new SKSvg();
    if (svg.Load(input) is not { } picture)
    {
        Console.Error.WriteLine($"Could not load {input}");
        return 2;
    }

    var bounds = picture.CullRect;
    var info = new SKImageInfo(size, size, SKColorType.Rgba8888, SKAlphaType.Premul);
    using var surface = SKSurface.Create(info);
    var canvas = surface.Canvas;
    canvas.Clear(SKColors.Transparent);
    canvas.Scale(size / bounds.Width, size / bounds.Height);
    canvas.Translate(-bounds.Left, -bounds.Top);
    canvas.DrawPicture(picture);
    canvas.Flush();

    using var image = surface.Snapshot();
    using var data = image.Encode(SKEncodedImageFormat.Png, 100);
    Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(output))!);
    using (var fs = File.Create(output)) data.SaveTo(fs);
    Console.WriteLine($"{input} -> {output} ({size}px)");
}
return 0;
