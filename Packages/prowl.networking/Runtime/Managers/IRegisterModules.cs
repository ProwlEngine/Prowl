using Prowl.Runtime;
﻿namespace Prowl.Networking
{
    public interface IRegisterModules
    {
        void RegisterModules(ModulesCollection modules, bool asServer);

        bool isPromotingToServer { get; }

        bool isTranferingToNewServer { get; }
    }
}
