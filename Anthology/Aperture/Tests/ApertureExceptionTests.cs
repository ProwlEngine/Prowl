// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

namespace Prowl.Aperture.Tests;

/// <summary>Tests for what an <see cref="ApertureException"/> says about a file or stream that can't be used.</summary>
public sealed class ApertureExceptionTests
{
    private static readonly string s_missing = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString(), "missing.dds");

    [Fact]
    public void FileErrors_NameTheFileAndKeepTheCause()
    {
        Action[] actions =
        [
            () => Image.Load(s_missing),
            () => Image.Identify(s_missing),
            () => TextureData.Load(s_missing),
            () => SaveTo(s_missing),
        ];

        Assert.All(actions, action =>
        {
            ApertureException exception = Assert.Throws<ApertureException>(action);

            Assert.Equal(ApertureError.IoError, exception.Error);
            Assert.Contains(s_missing, exception.Message, StringComparison.Ordinal);
            Assert.IsType<DirectoryNotFoundException>(exception.InnerException);
        });
    }

    [Fact]
    public void Load_UnreadableStream_KeepsTheCause()
    {
        MemoryStream stream = new();
        stream.Dispose();

        ApertureException exception = Assert.Throws<ApertureException>(() => Image.Load(stream));

        Assert.Equal(ApertureError.IoError, exception.Error);
        Assert.IsType<ObjectDisposedException>(exception.InnerException);
    }

    [Theory]
    [InlineData(PixelFormat.Rgb8)]
    [InlineData(PixelFormat.RgbF32)] // converted before it is written
    public void Save_UnwritableStream_KeepsTheCause(PixelFormat format)
    {
        using Image image = Image.FromPixels(new byte[format.BytesPerPixel()], 1, 1, format);
        EncodeOptions options = new() { Format = ImageFormat.Png };
        using MemoryStream stream = new(new byte[4]); // too small, and can't grow

        Assert.False(image.TrySave(stream, options, out ApertureError error));
        Assert.Equal(ApertureError.IoError, error);

        ApertureException exception = Assert.Throws<ApertureException>(() => image.Save(stream, options));
        Assert.Equal(ApertureError.IoError, exception.Error);
        Assert.IsType<NotSupportedException>(exception.InnerException);
    }

    [Fact]
    public void Save_FileWithAFailingEncoder_KeepsTheCause()
    {
        using Image image = Image.FromPixels([1, 2, 3], 1, 1, PixelFormat.Rgb8);
        ImageEncoderRegistry.Register(new FailingEncoder());
        try
        {
            ApertureException exception = Assert.Throws<ApertureException>(
                () => image.Save(s_missing, new EncodeOptions { Format = ImageFormat.Bmp }));

            Assert.Equal(ApertureError.IoError, exception.Error);
            Assert.Same(FailingEncoder.Failure, exception.InnerException);
        }
        finally
        {
            ImageEncoderRegistry.Unregister(ImageFormat.Bmp);
        }
    }

    [Fact]
    public void Load_BadData_HasNoCause()
    {
        ApertureException exception = Assert.Throws<ApertureException>(() => Image.Load([1, 2, 3]));

        Assert.Equal(ApertureError.UnknownFormat, exception.Error);
        Assert.Null(exception.InnerException);
    }

    private static void SaveTo(string path)
    {
        using Image image = Image.FromPixels([1, 2, 3], 1, 1, PixelFormat.Rgb8);
        image.Save(path, new EncodeOptions { Format = ImageFormat.Png });
    }

    private sealed class FailingEncoder : IImageEncoder
    {
        public static readonly IOException Failure = new("No.");

        public ImageFormat Format => ImageFormat.Bmp;
        public string FileExtension => ".bmp";
        public IReadOnlyList<PixelFormat> SupportedPixelFormats => [PixelFormat.Rgb8];
        public PixelFormat PreferredPixelFormat => PixelFormat.Rgb8;

        public bool TryEncode(ImageFrame frame, EncodeOptions options, Stream destination, out ApertureError error) => throw Failure;
    }
}
