using Prowl.Runtime;
﻿using System;

namespace Prowl.Networking
{
    [Flags]
    public enum StartFlags
    {
        /// <summary>
        /// No flags.
        /// </summary>
        None = 0,

        /// <summary>
        /// Start when playing in the editor.
        /// </summary>
        Editor = 1,


        /// <summary>
        /// Start in a player build with a window.
        /// </summary>
        ClientBuild = 2,

        /// <summary>
        /// Start in a headless player build.
        /// </summary>
        ServerBuild = 4
    }
}