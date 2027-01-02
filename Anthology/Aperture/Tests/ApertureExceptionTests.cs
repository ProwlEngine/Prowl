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
}
