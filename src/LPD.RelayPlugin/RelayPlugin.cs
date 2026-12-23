using System;
using LPD.Core.Relay;
using Microsoft.Xrm.Sdk;

namespace LPD.Relay
{
    /// <summary>
    /// Live Plugin Debugger relay: writes the execution context of the step it twins, sealed for the session that
    /// registered it, into the relay table. Contains no business logic and never makes the operation fail.
    /// </summary>
    public sealed class RelayPlugin : IPlugin
    {
        private readonly RelayStepConfiguration _configuration;

        public RelayPlugin(string unsecureConfiguration, string secureConfiguration)
        {
            _configuration = RelayStepConfiguration.Parse(unsecureConfiguration);
        }

        public void Execute(IServiceProvider serviceProvider) => RelayCapture.Run(serviceProvider, _configuration);
    }
}
