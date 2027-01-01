using System;
using System.Text;
using Prowl.Networking.Pooling;
using Prowl.Runtime;
using Prowl.Vector;
namespace Prowl.Networking.Modules
{
    public struct GameObjectPrototype : IDisposable
    {
        public Float3 position;
        public Quaternion rotation;
        public Float3 scale;
        public NetworkID? parentID;
        public readonly int[] path;
        public readonly int? defaultParentSiblingIndex;
        public DisposableList<GameObjectFrameworkPiece> framework;

        public GameObjectPrototype(
            Float3 position,
            Quaternion rotation,
            Float3 scale,
            NetworkID? parentID,
            int[] path,
            DisposableList<GameObjectFrameworkPiece> framework,
            int? defaultParentSiblingIndex)
        {
            this.position = position;
            this.rotation = rotation;
            this.scale = scale;
            this.framework = framework;
            this.parentID = parentID;
            this.path = path;
            this.defaultParentSiblingIndex = defaultParentSiblingIndex;
        }

        public void Dispose()
        {
            framework.Dispose();
        }

        public GameObjectPrototype Clone()
        {
            // Pieces are immutable and their path arrays are never written after creation, so a
            // clone shares them; it runs once per observer of every spawn.
            var newFramework = DisposableList<GameObjectFrameworkPiece>.Create(framework.Count);
            for (int i = 0; i < framework.Count; i++)
            {
                var piece = framework[i];
                newFramework.Add(piece.inversedRelativePath != null
                    ? piece
                    : new GameObjectFrameworkPiece(piece.localTransform, piece.pid, piece.id, piece.childCount,
                        piece.isActive, Array.Empty<int>()));
            }
            return new GameObjectPrototype(
                position,
                rotation,
                scale,
                parentID,
                path,
                newFramework,
                defaultParentSiblingIndex);
        }

        public override string ToString()
        {
            StringBuilder builder = new();

            if (framework.isDisposed)
            {
                builder.Append($"GameObjectPrototype: DISPOSED\n");
            }
            else
            {
                builder.Append($"GameObjectPrototype: {{\n    ");
                for (int i = 0; i < framework.Count; i++)
                {
                    builder.Append(framework[i]);
                    if (i < framework.Count - 1)
                        builder.Append("\n    ");
                }
                builder.Append("\n}");
            }

            return builder.ToString();
        }
    }
}
