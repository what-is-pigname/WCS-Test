using System;
using AgvInterface.Tests.IntegrationTests;
using AgvInterface.Tests.UnitTests;

namespace AgvInterface.Tests
{
    internal static class Program
    {
        private static int Main(string[] args)
        {
            try
            {
                Console.WriteLine("Running AgvInterface.Tests (Stage 1 + Stage 2 + Stage 3 + Stage 4)...");

                FoundationTests.Run();
                Console.WriteLine("PASS: FoundationTests");

                SqliteTaskSessionRepositoryTests.Run();
                Console.WriteLine("PASS: SqliteTaskSessionRepositoryTests");

                ExcelIoConfigProviderTests.Run();
                Console.WriteLine("PASS: ExcelIoConfigProviderTests");

                JsonRcsTaskConfigProviderTests.Run();
                Console.WriteLine("PASS: JsonRcsTaskConfigProviderTests");

                AsyncRollingFileEventLoggerTests.Run();
                Console.WriteLine("PASS: AsyncRollingFileEventLoggerTests");

                McPlcClientAdapterTests.Run();
                Console.WriteLine("PASS: McPlcClientAdapterTests");

                StationMonitorTests.Run();
                Console.WriteLine("PASS: StationMonitorTests");

                Stage3WpfViewModelTests.Run();
                Console.WriteLine("PASS: Stage3WpfViewModelTests");

                RcsAdapterAndCallbackTests.Run();
                Console.WriteLine("PASS: RcsAdapterAndCallbackTests");

                FullSimulationIntegrationTests.Run();
                Console.WriteLine("PASS: FullSimulationIntegrationTests");

                Console.WriteLine("ALL STAGE 1-4 TESTS PASSED.");
                return 0;
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine("TEST FAILED: " + ex);
                return 1;
            }
        }
    }
}
