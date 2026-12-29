// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using Prowl.Echo;

namespace Tests.Types;

public class ObjectWithAttributes
{
    [FormerlySerializedAs("oldName")]
    public string NewName = "Test";

    [IgnoreOnNull]
    public string? OptionalField = null;

    [SerializeField]
#pragma warning disable CS0414 // Read by the serializer
    private float[] privateField = null;
#pragma warning restore CS0414
}
