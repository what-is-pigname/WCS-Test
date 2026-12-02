using System;
using System.IO;
using System.Linq;
using AgvInterface.Core;
using AgvInterface.Core.Models;
using AgvInterface.Core.Services;
using AgvInterface.Infrastructure.Configuration;
using AgvInterface.Tests.Framework;

namespace AgvInterface.Tests.UnitTests
{
    public static class JsonRcsTaskConfigProviderTests
    {
        public static void Run()
        {
            string tempDir = Path.Combine(Path.GetTempPath(), "AgvInterfaceTests_Json_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(tempDir);
            try
            {
                TestDefaultAndSaveReload(tempDir);
                TestStationRunPointResolutionAndSharedTaskNo(tempDir);
                TestValidationRejectsMissingDuplicateAndLocalhost(tempDir);
            }
            finally
            {
                try { Directory.Delete(tempDir, true); } catch { }
            }
        }

        private static void TestDefaultAndSaveReload(string dir)
        {
            string path = Path.Combine(dir, "RcsTaskConfig.json");
            var provider = new JsonRcsTaskConfigProvider();
            provider.EnsureDefaultConfig(path);
            Assert.IsTrue(File.Exists(path));

            var cfg = provider.Load(path);
            Assert.AreEqual("Q1PICKcopy", cfg.SharedTaskTemplate);
            Assert.AreEqual(8, cfg.StationRunPoints.Count);
            Assert.AreEqual(8080, cfg.CallbackListener.Port);
            Assert.AreEqual("/agvcallteam", cfg.CallbackListener.CallbackPath);

            // Verify no TaskName field serialized
            string raw = File.ReadAllText(path);
            Assert.IsFalse(raw.Contains("TaskName"), "TaskName must not exist in RcsTaskConfig.json.");
        }

        private static void TestStationRunPointResolutionAndSharedTaskNo(string dir)
        {
            string path = Path.Combine(dir, "RcsTaskConfig_custom.json");
            var cfg = JsonRcsTaskConfigProvider.CreateDefaultConfig();
            cfg.Pick.TaskNo = "COMMON_NO";
            cfg.Drop.TaskNo = "COMMON_NO";
            cfg.CallbackListener.BindLanIp = "192.168.10.225";

            // Configure distinct Pick and Drop RunPoints per station
            var e1 = cfg.StationRunPoints.First(s => s.PlcId == "EF-G" && s.StationId == "E1");
            e1.PickRunPoint = "RP_E1_PICK";
            e1.DropRunPoint = "RP_E1_DROP";

            var a21 = cfg.StationRunPoints.First(s => s.PlcId == "A2" && s.StationId == "X1");
            a21.PickRunPoint = "RP_A21_PICK";
            a21.DropRunPoint = "RP_A21_DROP";

            var provider = new JsonRcsTaskConfigProvider();
            provider.Save(path, cfg);

            var loaded = provider.Load(path);
            Assert.AreEqual("COMMON_NO", loaded.Pick.TaskNo);
            Assert.AreEqual("COMMON_NO", loaded.Drop.TaskNo);
            Assert.AreEqual("RP_E1_PICK", RcsTaskConfigHelper.ResolveRunPoint(loaded, "EF-G", "E1", TransferOperationType.Pick));
            Assert.AreEqual("RP_E1_DROP", RcsTaskConfigHelper.ResolveRunPoint(loaded, "EF-G", "E1", TransferOperationType.Drop));
            Assert.AreEqual("RP_A21_PICK", RcsTaskConfigHelper.ResolveRunPoint(loaded, "A2", "X1", TransferOperationType.Pick));
            Assert.AreEqual("RP_A21_DROP", RcsTaskConfigHelper.ResolveRunPoint(loaded, "A2", "X1", TransferOperationType.Drop));

            // Unconfigured (blank) station RunPoint must throw when resolved
            bool threwEmpty = false;
            try
            {
                RcsTaskConfigHelper.ResolveRunPoint(loaded, "EF-G", "E2", TransferOperationType.Pick);
            }
            catch (InvalidOperationException)
            {
                threwEmpty = true;
            }
            Assert.IsTrue(threwEmpty, "Empty RunPoint must throw InvalidOperationException.");
        }

        private static void TestValidationRejectsMissingDuplicateAndLocalhost(string dir)
        {
            var cfg = JsonRcsTaskConfigProvider.CreateDefaultConfig();
            cfg.CallbackListener.BindLanIp = "localhost";
            cfg.StationRunPoints.Add(new StationRunPointConfig { PlcId = "EF-G", StationId = "E1", PickRunPoint = "X", DropRunPoint = "Y" });

            var enabledStations = ExcelIoConfigProvider.CreateDefaultConfiguration().Stations;
            cfg.StationRunPoints.RemoveAll(s => s.PlcId == "A2" && s.StationId == "X4");

            var errors = RcsTaskConfigHelper.Validate(cfg, enabledStations);
            Assert.IsTrue(errors.Any(e => e.Field == "BindLanIp"), "Must reject localhost in BindLanIp.");
            Assert.IsTrue(errors.Any(e => e.Message.Contains("Duplicate StationRunPoint")), "Must reject duplicate StationRunPoint.");
            Assert.IsTrue(errors.Any(e => e.Message.Contains("Missing StationRunPoint")), "Must detect missing enabled station RunPoint.");
        }
    }
}
