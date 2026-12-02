using System;
using System.IO;
using System.IO.Packaging;
using System.Linq;
using System.Xml.Linq;
using AgvInterface.Core.Models;
using AgvInterface.Infrastructure.Configuration;
using AgvInterface.Tests.Framework;

namespace AgvInterface.Tests.UnitTests
{
    public static class ExcelIoConfigProviderTests
    {
        private static readonly XNamespace NsMain = "http://schemas.openxmlformats.org/spreadsheetml/2006/main";

        public static void Run()
        {
            string tempDir = Path.Combine(Path.GetTempPath(), "AgvInterfaceTests_Excel_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(tempDir);
            try
            {
                TestCreateSampleAndLoad(tempDir);
                TestExcelStyleEditsAndSharedReadOpen(tempDir);
                TestValidationRejectsDuplicateAddressInSamePlc(tempDir);
                TestValidationRejectsMissingMandatorySignal(tempDir);
                TestValidationRejectsHardwareXWrite(tempDir);
            }
            finally
            {
                try { Directory.Delete(tempDir, true); } catch { }
            }
        }

        private static void TestCreateSampleAndLoad(string dir)
        {
            string xlsx = Path.Combine(dir, "PlcIoConfig.xlsx");
            var provider = new ExcelIoConfigProvider();
            provider.EnsureSamplePlcIoConfig(xlsx);
            Assert.IsTrue(File.Exists(xlsx), "Sample PlcIoConfig.xlsx must be generated.");

            var cfg = provider.LoadPlcIoConfig(xlsx);
            Assert.AreEqual(2, cfg.Plcs.Count, "Expected 2 PLCs (EF-G and A2).");
            Assert.AreEqual(8, cfg.Stations.Count, "Expected 8 stations.");
            Assert.AreEqual(40, cfg.IoMappings.Count, "Expected 40 D-register mappings (no M9200).");
            Assert.AreEqual(19, cfg.ValueDefinitions.Count, "Expected 19 Value_Definitions.");
            Assert.IsFalse(cfg.IoMappings.Any(m => m.Address == "M9200"), "M9200 must not be in default IO_Mapping.");
        }

        private static void TestExcelStyleEditsAndSharedReadOpen(string dir)
        {
            string xlsx = Path.Combine(dir, "PlcIoConfig_ExcelEdited.xlsx");
            var provider = new ExcelIoConfigProvider();
            provider.EnsureSamplePlcIoConfig(xlsx);

            // Simulate Microsoft Excel edits inside sheet1.xml (PLC_Config):
            // 1) Change Port of EF-G from 5000 to 5007
            // 2) Replace shared string PLC_Name with inlineStr rich-style edit
            // 3) Keep an open FileShare.ReadWrite lock simulating Excel open while loading
            using (var pkg = Package.Open(xlsx, FileMode.Open, FileAccess.ReadWrite))
            {
                var sheet1 = pkg.GetPart(new Uri("/xl/worksheets/sheet1.xml", UriKind.Relative));
                XDocument doc;
                using (var s = sheet1.GetStream(FileMode.Open, FileAccess.Read))
                {
                    doc = XDocument.Load(s);
                }

                var rows = doc.Root.Element(NsMain + "sheetData").Elements(NsMain + "row").ToList();
                // Row 2 = EF-G: E2 is Port (col 5), B2 is PLC_Name (col 2)
                var portCell = rows[1].Elements(NsMain + "c").First(c => (string)c.Attribute("r") == "E2");
                portCell.Element(NsMain + "v").Value = "5007";

                var nameCell = rows[1].Elements(NsMain + "c").First(c => (string)c.Attribute("r") == "B2");
                nameCell.Attribute("t").Value = "inlineStr";
                nameCell.Elements().Remove();
                nameCell.Add(new XElement(NsMain + "is", new XElement(NsMain + "t", "PLC EF-G Edited In Excel")));

                using (var s = sheet1.GetStream(FileMode.Create, FileAccess.Write))
                {
                    doc.Save(s);
                }
            }

            // Simulate Excel holding a read/write handle while our app loads config
            using (new FileStream(xlsx, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
            {
                var reloaded = provider.LoadPlcIoConfig(xlsx);
                var efg = reloaded.Plcs.First(p => p.PlcId == "EF-G");
                Assert.AreEqual(5007, efg.Port, "Edited Port 5007 must be read back.");
                Assert.AreEqual("PLC EF-G Edited In Excel", efg.PlcName, "inlineStr edit must be read back.");
            }
        }

        private static void TestValidationRejectsDuplicateAddressInSamePlc(string dir)
        {
            string xlsx = Path.Combine(dir, "dup_addr.xlsx");
            var cfg = ExcelIoConfigProvider.CreateDefaultConfiguration();
            // Duplicate D1500 inside EF-G (E2 using E1's D1500)
            cfg.IoMappings.First(m => m.PlcId == "EF-G" && m.StationId == "E2" && m.SignalName == "PLC_MissionRequest").Address = "D1500";
            var provider = new ExcelIoConfigProvider();
            provider.WriteWorkbook(xlsx, cfg);

            bool threw = false;
            try
            {
                provider.LoadPlcIoConfig(xlsx);
            }
            catch (ConfigurationValidationException ex)
            {
                threw = ex.Errors.Any(e => e.Message.IndexOf("Duplicate address", StringComparison.OrdinalIgnoreCase) >= 0);
            }
            Assert.IsTrue(threw, "Duplicate address within same PLC must fail validation.");
        }

        private static void TestValidationRejectsMissingMandatorySignal(string dir)
        {
            string xlsx = Path.Combine(dir, "missing_signal.xlsx");
            var cfg = ExcelIoConfigProvider.CreateDefaultConfiguration();
            cfg.IoMappings.RemoveAll(m => m.PlcId == "A2" && m.StationId == "X4" && m.SignalName == "AGV_Transfer");
            var provider = new ExcelIoConfigProvider();
            provider.WriteWorkbook(xlsx, cfg);

            bool threw = false;
            try
            {
                provider.LoadPlcIoConfig(xlsx);
            }
            catch (ConfigurationValidationException ex)
            {
                threw = ex.Errors.Any(e => e.Message.IndexOf("missing required signal 'AGV_Transfer'", StringComparison.OrdinalIgnoreCase) >= 0);
            }
            Assert.IsTrue(threw, "Missing mandatory signal must fail validation.");
        }

        private static void TestValidationRejectsHardwareXWrite(string dir)
        {
            string xlsx = Path.Combine(dir, "x_write.xlsx");
            var cfg = ExcelIoConfigProvider.CreateDefaultConfiguration();
            var target = cfg.IoMappings.First(m => m.PlcId == "EF-G" && m.StationId == "E1" && m.SignalName == "AGV_Transfer");
            target.Address = "X10";
            target.DataType = AgvInterface.Core.IoDataType.Bool;
            var provider = new ExcelIoConfigProvider();
            provider.WriteWorkbook(xlsx, cfg);

            bool threw = false;
            try
            {
                provider.LoadPlcIoConfig(xlsx);
            }
            catch (ConfigurationValidationException ex)
            {
                threw = ex.Errors.Any(e => e.Message.IndexOf("Hardware input 'X'", StringComparison.OrdinalIgnoreCase) >= 0);
            }
            Assert.IsTrue(threw, "Writing to hardware X device must fail validation.");
        }
    }
}
