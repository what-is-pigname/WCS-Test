using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Web.Script.Serialization;
using AgvInterface.Core.Models;
using AgvInterface.Core.Services;

namespace AgvInterface.Infrastructure.Configuration
{
    /// <summary>
    /// Reads, validates, and atomically saves RcsTaskConfig.json with per-station Pick/Drop RunPoints
    /// and shared Q1PICKcopy Pick/Drop task settings (without TaskName).
    /// </summary>
    public class JsonRcsTaskConfigProvider
    {
        private static readonly JavaScriptSerializer Serializer = new JavaScriptSerializer
        {
            MaxJsonLength = int.MaxValue,
            RecursionLimit = 64
        };

        public RcsTaskConfig Load(string filePath, IEnumerable<StationConfig> enabledStations = null)
        {
            if (string.IsNullOrWhiteSpace(filePath))
                throw new ArgumentException("JSON config path is required.", nameof(filePath));
            if (!File.Exists(filePath))
                throw new FileNotFoundException("RcsTaskConfig.json not found: " + filePath, filePath);

            string json = File.ReadAllText(filePath, Encoding.UTF8);
            var cfg = Serializer.Deserialize<RcsTaskConfig>(json);
            var errors = RcsTaskConfigHelper.Validate(cfg, enabledStations);
            if (errors.Count > 0)
                throw new ConfigurationValidationException("RcsTaskConfig.json validation failed.", errors);

            return cfg;
        }

        public void EnsureDefaultConfig(string filePath)
        {
            if (string.IsNullOrWhiteSpace(filePath))
                throw new ArgumentException("JSON config path is required.", nameof(filePath));
            if (File.Exists(filePath)) return;

            Save(filePath, CreateDefaultConfig());
        }

        public void Save(string filePath, RcsTaskConfig config)
        {
            if (string.IsNullOrWhiteSpace(filePath))
                throw new ArgumentException("JSON config path is required.", nameof(filePath));

            var errors = RcsTaskConfigHelper.Validate(config);
            if (errors.Count > 0)
                throw new ConfigurationValidationException("Cannot save invalid RcsTaskConfig.", errors);

            string fullPath = Path.GetFullPath(filePath);
            string dir = Path.GetDirectoryName(fullPath);
            if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
                Directory.CreateDirectory(dir);

            string rawJson = Serializer.Serialize(config);
            string prettyJson = FormatJson(rawJson);

            string tempPath = fullPath + ".tmp";
            File.WriteAllText(tempPath, prettyJson, Encoding.UTF8);
            if (File.Exists(fullPath))
                File.Delete(fullPath);
            File.Move(tempPath, fullPath);
        }

        public static RcsTaskConfig CreateDefaultConfig()
        {
            return new RcsTaskConfig
            {
                Connection = new RcsConnectionConfig
                {
                    Host = "192.168.10.11",
                    Port = 8182,
                    ClientCode = "ETEK",
                    TokenCode = string.Empty,
                    TimeoutMs = 10000,
                    MapCode = string.Empty,
                    MapShortName = string.Empty
                },
                CallbackListener = new CallbackListenerConfig
                {
                    BindLanIp = string.Empty,
                    Port = 8080,
                    CallbackPath = "/agvcallteam",
                    Enabled = true
                },
                SharedTaskTemplate = "Q1PICKcopy",
                Pick = new RcsOperationTemplateConfig
                {
                    TaskNo = "PICK_01",
                    AgvCode = string.Empty,
                    RackCode = string.Empty
                },
                Drop = new RcsOperationTemplateConfig
                {
                    TaskNo = "DROP_01",
                    AgvCode = string.Empty,
                    RackCode = string.Empty
                },
                StationRunPoints = new List<StationRunPointConfig>
                {
                    new StationRunPointConfig { PlcId = "EF-G", StationId = "E1",   PickRunPoint = string.Empty, DropRunPoint = string.Empty },
                    new StationRunPointConfig { PlcId = "EF-G", StationId = "E2",   PickRunPoint = string.Empty, DropRunPoint = string.Empty },
                    new StationRunPointConfig { PlcId = "EF-G", StationId = "G1",   PickRunPoint = string.Empty, DropRunPoint = string.Empty },
                    new StationRunPointConfig { PlcId = "EF-G", StationId = "G2",   PickRunPoint = string.Empty, DropRunPoint = string.Empty },
                    new StationRunPointConfig { PlcId = "A2",   StationId = "X1",   PickRunPoint = string.Empty, DropRunPoint = string.Empty },
                    new StationRunPointConfig { PlcId = "A2",   StationId = "X2",   PickRunPoint = string.Empty, DropRunPoint = string.Empty },
                    new StationRunPointConfig { PlcId = "A2",   StationId = "X3",   PickRunPoint = string.Empty, DropRunPoint = string.Empty },
                    new StationRunPointConfig { PlcId = "A2",   StationId = "X4",   PickRunPoint = string.Empty, DropRunPoint = string.Empty }
                },
                AgvIdMapping = new Dictionary<string, int>
                {
                    { "22444", 1 },
                    { "22445", 2 },
                    { "34296", 3 }
                },
                Timeouts = new RcsTimeoutsConfig()
            };
        }

        private static string FormatJson(string json)
        {
            var sb = new StringBuilder(json.Length * 2);
            int indent = 0;
            bool inQuotes = false;
            bool escaped = false;

            for (int i = 0; i < json.Length; i++)
            {
                char ch = json[i];
                if (escaped)
                {
                    sb.Append(ch);
                    escaped = false;
                    continue;
                }
                if (ch == '\\' && inQuotes)
                {
                    sb.Append(ch);
                    escaped = true;
                    continue;
                }
                if (ch == '"')
                {
                    sb.Append(ch);
                    inQuotes = !inQuotes;
                    continue;
                }
                if (inQuotes)
                {
                    sb.Append(ch);
                    continue;
                }

                switch (ch)
                {
                    case '{':
                    case '[':
                        sb.Append(ch);
                        sb.AppendLine();
                        indent++;
                        sb.Append(' ', indent * 2);
                        break;
                    case '}':
                    case ']':
                        sb.AppendLine();
                        indent = Math.Max(0, indent - 1);
                        sb.Append(' ', indent * 2);
                        sb.Append(ch);
                        break;
                    case ',':
                        sb.Append(ch);
                        sb.AppendLine();
                        sb.Append(' ', indent * 2);
                        break;
                    case ':':
                        sb.Append(": ");
                        break;
                    default:
                        if (!char.IsWhiteSpace(ch))
                            sb.Append(ch);
                        break;
                }
            }

            return sb.ToString();
        }
    }
}
