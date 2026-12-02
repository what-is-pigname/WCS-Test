using System;
using System.Runtime.CompilerServices;

[assembly: InternalsVisibleTo("AgvInterface.Tests")]

namespace AgvInterface.Infrastructure
{
    /// <summary>
    /// Stage 1 Foundation marker verifying project references to Core,
    /// MitsubishiMc.Client, and Rcs2000.Client on .NET Framework 4.8.
    /// </summary>
    public static class InfrastructureAssemblyInfo
    {
        public static string VerifyLinkedModules()
        {
            return typeof(MitsubishiMc.Client.McClient).FullName + " | " +
                   typeof(Rcs2000.Client.Rcs2000Client).FullName;
        }
    }
}
