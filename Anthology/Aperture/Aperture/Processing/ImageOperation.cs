// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

namespace Prowl.Aperture.Processing;

/// <summary>
/// One change <see cref="ImageProcessor"/> makes to a picture. How the picture is stored, before or after, is not an
/// operation's business: the source's labels say how to read it, and an <see cref="OutputSpecification"/> how to write
/// it. Operations are data: records with value equality. Only Aperture defines them.
/// </summary>
/// <remarks>
/// Every operation is given float RGBA, holding linear light where the colour space is known and the stored values where
/// it is not. Whatever else one needs of its input it asks for in <see cref="GetInputInfo"/>.
/// </remarks>
public abstract record ImageOperation
{
    // Only Aperture can derive from this. Each operation also implements IInPlaceOperation or
    // ITransferOperation, which say how it runs.
    private protected ImageOperation() { }

    /// <summary>
    /// The size and pixel meaning of the surface this operation produces from one described by
    /// <paramref name="input"/>, as <see cref="GetInputInfo"/> asked for it. Throws when the input lacks something the operation needs, or a parameter is invalid.
    /// </summary>
    internal virtual WorkingSurfaceInfo GetOutputInfo(WorkingSurfaceInfo input) => input;

    /// <summary>
    /// The surface this operation has to be given in place of one described by <paramref name="input"/>, which the
    /// pipeline converts to first. Only the alpha mode can be converted. Making colour straight loses that of pixels
    /// with no alpha, so an operation asks for it only when premultiplied colour gives it the wrong picture.
    /// </summary>
    internal virtual WorkingSurfaceInfo GetInputInfo(WorkingSurfaceInfo input) => input;

    /// <summary>
    /// Whether every pixel of a surface described by <paramref name="input"/> comes through as it is, so the
    /// operation need not run. Only asked about an
    /// input <see cref="GetOutputInfo"/> accepts.
    /// </summary>
    internal virtual bool CanSkip(WorkingSurfaceInfo input) => false;
}

/// <summary>An operation that rewrites each pixel from that pixel alone, so it runs in place.</summary>
internal interface IInPlaceOperation
{
    /// <summary>Rewrites every pixel of <paramref name="surface"/>.</summary>
    void Execute(WorkingSurface surface);
}

/// <summary>An operation that reads one surface and writes another, the two never being the same.</summary>
internal interface ITransferOperation
{
    /// <summary>
    /// Fills <paramref name="destination"/>, already sized and labelled as <see cref="ImageOperation.GetOutputInfo"/>
    /// said, from <paramref name="source"/>.
    /// </summary>
    void Execute(WorkingSurface source, WorkingSurface destination);
}

/// <summary>The size and pixel meaning of a <see cref="WorkingSurface"/>, known before any pixels exist.</summary>
internal readonly record struct WorkingSurfaceInfo(int Width, int Height,
    ColorSpace ColorSpace, AlphaMode Alpha, RowOrder RowOrder)
{
    /// <summary>
    /// How red, green and blue hold unit normals, or <c>null</c> when they hold colour. A mip chain renormalizes the
    /// levels it builds from a surface that holds normals.
    /// </summary>
    public NormalEncoding? Normals { get; init; }

    /// <summary>Whether red, green and blue can differ, so storing the surface takes colour channels rather than grey.</summary>
    public bool HasColor { get; init; }

    /// <summary>Whether alpha can be other than opaque, so storing the surface takes an alpha channel.</summary>
    public bool HasAlpha { get; init; }

    /// <summary>
    /// Whether values can be more than one either side of zero, or NaN. Integer formats hold none, but some operations
    /// make them.
    /// </summary>
    public bool Unbounded { get; init; }

    /// <summary>
    /// The same surface with alpha divided out of its colour. One that does not say what its alpha means stays as it
    /// is; an operation that cannot work with that refuses it with <see cref="RequireAlpha"/>.
    /// </summary>
    public WorkingSurfaceInfo WithStraightAlpha() => Alpha == AlphaMode.Premultiplied ? this with { Alpha = AlphaMode.Straight } : this;

    /// <summary>Throws unless the colour space is known, naming the operation that needs it.</summary>
    public void RequireColorSpace(string operation)
    {
        if (ColorSpace == ColorSpace.Unspecified)
            throw new InvalidOperationException($"{operation} needs to know the image's colour space. Set {nameof(DecodeOptions)}.{nameof(DecodeOptions.ColorSpace)} when loading it.");
    }

    /// <summary>
    /// Throws when the image is labelled sRGB, naming the operation that reads its values as data rather than light.
    /// </summary>
    public void RefuseSrgb(string operation)
    {
        if (ColorSpace == ColorSpace.Srgb)
            throw new InvalidOperationException($"{operation} reads the stored values as data, but the image is labelled sRGB, so they would arrive bent by the sRGB curve. Set {nameof(DecodeOptions)}.{nameof(DecodeOptions.ColorSpace)} to {nameof(ColorSpace.LinearSrgb)} when loading it.");
    }

    /// <summary>Throws unless the alpha mode is known, naming the operation that needs it.</summary>
    public void RequireAlpha(string operation)
    {
        if (Alpha == AlphaMode.Unspecified)
            throw new InvalidOperationException($"{operation} needs to know the image's alpha mode. Set {nameof(DecodeOptions)}.{nameof(DecodeOptions.Alpha)} when loading it.");
    }
}
