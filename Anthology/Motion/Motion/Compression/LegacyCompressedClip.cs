using System.IO;

using Prowl.Vector;
using Prowl.Vector.Spatial;

namespace Prowl.Motion;

// Reads the compressed clip layout of Motion data versions 1 and 2, where every animated rotation took
// three 16 bit words per frame and every animated translation and scale component 16 bits across its
// range. The frames are decoded so the clip can be compressed again in the current layout.
internal static class LegacyCompressedClip
{
    /// <summary>Reads the old track data and decodes it to one pose per frame.</summary>
    internal static Pose[] ReadFrames(BinaryReader reader, Skeleton skeleton, int frameCount, bool isAdditive)
    {
        int boneCount = skeleton.BoneCount;
        var frames = new Pose[frameCount];
        for (int f = 0; f < frameCount; f++)
            frames[f] = new Pose(skeleton);

        for (int b = 0; b < boneCount; b++)
        {
            bool rotationStatic = reader.ReadBoolean();
            bool translationStatic = reader.ReadBoolean();
            bool scaleStatic = reader.ReadBoolean();
            Quaternion staticRotation = MotionBinary.ReadQuaternion(reader);
            Float3 staticTranslation = MotionBinary.ReadFloat3(reader);
            Float3 staticScale = MotionBinary.ReadFloat3(reader);
            Float3 translationMin = MotionBinary.ReadFloat3(reader);
            Float3 translationRange = MotionBinary.ReadFloat3(reader);
            Float3 scaleMin = MotionBinary.ReadFloat3(reader);
            Float3 scaleRange = MotionBinary.ReadFloat3(reader);
            ushort[]? rotationData = ReadWords(reader, frameCount);
            ushort[]? translationData = ReadWords(reader, frameCount);
            ushort[]? scaleData = ReadWords(reader, frameCount);

            for (int f = 0; f < frameCount; f++)
            {
                Quaternion rotation = rotationStatic || rotationData is null
                    ? staticRotation
                    : Quantization.DecodeQuaternion(rotationData[f * 3], rotationData[f * 3 + 1], rotationData[f * 3 + 2]);
                Float3 translation = translationStatic || translationData is null
                    ? staticTranslation
                    : DecodeVector(translationData, f, translationMin, translationRange);
                Float3 scale = scaleStatic || scaleData is null
                    ? staticScale
                    : DecodeVector(scaleData, f, scaleMin, scaleRange);
                frames[f].WriteLocal(b, new Transform3D(translation, rotation, scale));
            }
        }

        for (int c = 0; c < skeleton.FloatChannelCount; c++)
        {
            if (reader.ReadBoolean())
            {
                float constant = reader.ReadSingle();
                for (int f = 0; f < frameCount; f++)
                    frames[f].WriteFloat(c, constant);
                continue;
            }

            int length = reader.ReadInt32();
            if (length != frameCount)
                throw new InvalidDataException("A compressed float channel does not match the clip's frame count.");
            for (int f = 0; f < frameCount; f++)
                frames[f].WriteFloat(c, reader.ReadSingle());
        }

        foreach (Pose frame in frames)
            frame.FinishWrite(isAdditive ? PoseState.AdditivePose : PoseState.Pose);
        return frames;
    }

    /// <summary>Reads a word array, three words per frame, or null when the channel was static.</summary>
    private static ushort[]? ReadWords(BinaryReader reader, int frameCount)
    {
        int length = reader.ReadInt32();
        if (length < 0)
            return null;
        if (length != frameCount * 3)
            throw new InvalidDataException("A compressed track does not match the clip's frame count.");

        var data = new ushort[length];
        for (int i = 0; i < length; i++)
            data[i] = reader.ReadUInt16();
        return data;
    }

    private static Float3 DecodeVector(ushort[] data, int frame, Float3 min, Float3 range) => new(
        Quantization.DecodeFloat(data[frame * 3], min.X, range.X),
        Quantization.DecodeFloat(data[frame * 3 + 1], min.Y, range.Y),
        Quantization.DecodeFloat(data[frame * 3 + 2], min.Z, range.Z));
}
