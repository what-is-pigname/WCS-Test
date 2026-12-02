using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Packaging;
using System.Linq;
using System.Net;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using AgvInterface.Core;
using AgvInterface.Core.Models;

namespace AgvInterface.Infrastructure.Configuration
{
    /// <summary>
    /// Pure OpenXML (WindowsBase + System.Xml.Linq) Excel (.xlsx) reader, writer, and 6-layer validator for PlcIoConfig.xlsx.
    /// Zero external NuGet dependencies and fully compatible with Microsoft Excel-edited workbooks.
    /// </summary>
    public class ExcelIoConfigProvider
    {
        private static readonly XNamespace NsMain = "http://schemas.openxmlformats.org/spreadsheetml/2006/main";
        private static readonly XNamespace NsRel = "http://schemas.openxmlformats.org/officeDocument/2006/relationships";
        private static readonly XNamespace NsPkgRel = "http://schemas.openxmlformats.org/package/2006/relationships";

        private const string RelTypeOfficeDoc = "http://schemas.openxmlformats.org/officeDocument/2006/relationships/officeDocument";
        private const string RelTypeWorksheet = "http://schemas.openxmlformats.org/officeDocument/2006/relationships/worksheet";
        private const string RelTypeStyles = "http://schemas.openxmlformats.org/officeDocument/2006/relationships/styles";
        private const string RelTypeSharedStrings = "http://schemas.openxmlformats.org/officeDocument/2006/relationships/sharedStrings";

        private static readonly string[] MandatorySignals =
        {
            "PLC_MissionRequest",
            "PLC_ReadyTransfer",
            "PLC_MissionCompleted",
            "AGV_Transfer",
            "Mission_Feedback"
        };

        public PlcIoConfiguration LoadPlcIoConfig(string filePath)
        {
            if (string.IsNullOrWhiteSpace(filePath))
                throw new ArgumentException("Excel file path is required.", nameof(filePath));
            if (!File.Exists(filePath))
                throw new FileNotFoundException("PlcIoConfig.xlsx not found: " + filePath, filePath);

            Dictionary<string, List<Dictionary<string, string>>> sheets;
            using (var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
            using (var package = Package.Open(fs, FileMode.Open, FileAccess.Read))
            {
                sheets = ReadAllSheets(package);
            }

            return ParseAndValidate(sheets);
        }

        public void EnsureSamplePlcIoConfig(string filePath)
        {
            if (string.IsNullOrWhiteSpace(filePath))
                throw new ArgumentException("Excel file path is required.", nameof(filePath));
            if (File.Exists(filePath)) return;

            string dir = Path.GetDirectoryName(Path.GetFullPath(filePath));
            if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
                Directory.CreateDirectory(dir);

            var sample = CreateDefaultConfiguration();
            WriteWorkbook(filePath, sample);
        }

        public void WriteWorkbook(string filePath, PlcIoConfiguration config)
        {
            string fullPath = Path.GetFullPath(filePath);
            string dir = Path.GetDirectoryName(fullPath);
            if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
                Directory.CreateDirectory(dir);

            string tempPath = fullPath + ".tmp";
            var sharedStrings = new List<string>();
            var stringIndex = new Dictionary<string, int>(StringComparer.Ordinal);

            Func<string, int> intern = text =>
            {
                string key = text ?? string.Empty;
                int idx;
                if (!stringIndex.TryGetValue(key, out idx))
                {
                    idx = sharedStrings.Count;
                    sharedStrings.Add(key);
                    stringIndex[key] = idx;
                }
                return idx;
            };

            var sheetDefs = BuildSheetData(config, intern);

            if (File.Exists(tempPath)) File.Delete(tempPath);
            using (var fs = new FileStream(tempPath, FileMode.Create, FileAccess.ReadWrite, FileShare.None))
            using (var pkg = Package.Open(fs, FileMode.Create, FileAccess.ReadWrite))
            {
                var wbUri = new Uri("/xl/workbook.xml", UriKind.Relative);
                var wbPart = pkg.CreatePart(wbUri, "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet.main+xml", CompressionOption.Normal);
                pkg.CreateRelationship(wbUri, TargetMode.Internal, RelTypeOfficeDoc, "rId1");

                var stylesUri = new Uri("/xl/styles.xml", UriKind.Relative);
                var stylesPart = pkg.CreatePart(stylesUri, "application/vnd.openxmlformats-officedocument.spreadsheetml.styles+xml", CompressionOption.Normal);
                WriteXmlPart(stylesPart, BuildStylesXml());
                wbPart.CreateRelationship(new Uri("styles.xml", UriKind.Relative), TargetMode.Internal, RelTypeStyles, "rIdStyles");

                var sheetsEl = new XElement(NsMain + "sheets");
                for (int i = 0; i < sheetDefs.Count; i++)
                {
                    string relId = "rIdSheet" + (i + 1);
                    string relTarget = "worksheets/sheet" + (i + 1) + ".xml";
                    var sheetUri = new Uri("/xl/" + relTarget, UriKind.Relative);
                    var sheetPart = pkg.CreatePart(sheetUri, "application/vnd.openxmlformats-officedocument.spreadsheetml.worksheet+xml", CompressionOption.Normal);
                    WriteXmlPart(sheetPart, sheetDefs[i].Xml);
                    wbPart.CreateRelationship(new Uri(relTarget, UriKind.Relative), TargetMode.Internal, RelTypeWorksheet, relId);

                    sheetsEl.Add(new XElement(NsMain + "sheet",
                        new XAttribute("name", sheetDefs[i].Name),
                        new XAttribute("sheetId", (i + 1).ToString(CultureInfo.InvariantCulture)),
                        new XAttribute(NsRel + "id", relId)));
                }

                var sstUri = new Uri("/xl/sharedStrings.xml", UriKind.Relative);
                var sstPart = pkg.CreatePart(sstUri, "application/vnd.openxmlformats-officedocument.spreadsheetml.sharedStrings+xml", CompressionOption.Normal);
                WriteXmlPart(sstPart, BuildSharedStringsXml(sharedStrings));
                wbPart.CreateRelationship(new Uri("sharedStrings.xml", UriKind.Relative), TargetMode.Internal, RelTypeSharedStrings, "rIdSst");

                var wbDoc = new XDocument(
                    new XDeclaration("1.0", "utf-8", "yes"),
                    new XElement(NsMain + "workbook",
                        new XAttribute(XNamespace.Xmlns + "r", NsRel.NamespaceName),
                        sheetsEl));
                WriteXmlPart(wbPart, wbDoc);
            }

            if (File.Exists(fullPath))
                File.Delete(fullPath);
            File.Move(tempPath, fullPath);
        }

        public static PlcIoConfiguration CreateDefaultConfiguration()
        {
            var cfg = new PlcIoConfiguration();

            cfg.Plcs.Add(new PlcConfig
            {
                PlcId = "EF-G",
                PlcName = "PLC Line EF-G",
                Protocol = "MC_3E_BINARY",
                IpAddress = "192.168.10.131",
                Port = 5000,
                NetworkNo = 0,
                PcNo = 255,
                ConnectionTimeoutMs = 3000,
                PollingIntervalMs = 200,
                ReconnectDelayMs = 3000,
                Enable = true
            });
            cfg.Plcs.Add(new PlcConfig
            {
                PlcId = "A2",
                PlcName = "PLC Line A2",
                Protocol = "MC_3E_BINARY",
                IpAddress = "192.168.10.121",
                Port = 5000,
                NetworkNo = 0,
                PcNo = 255,
                ConnectionTimeoutMs = 3000,
                PollingIntervalMs = 200,
                ReconnectDelayMs = 3000,
                Enable = true
            });

            var stationDefs = new[]
            {
                Tuple.Create("EF-G", "E1", "Station E1", 1, 1500, 1600, 1),
                Tuple.Create("EF-G", "E2", "Station E2", 2, 1510, 1610, 1),
                Tuple.Create("EF-G", "G1", "Station G1", 3, 1520, 1620, 2),
                Tuple.Create("EF-G", "G2", "Station G2", 4, 1530, 1630, 2),
                Tuple.Create("A2",   "X1", "Station X1", 5, 1500, 1600, 1),
                Tuple.Create("A2",   "X2", "Station X2", 6, 1510, 1610, 1),
                Tuple.Create("A2",   "X3", "Station X3", 7, 1520, 1620, 2),
                Tuple.Create("A2",   "X4", "Station X4", 8, 1530, 1630, 2)
            };

            foreach (var st in stationDefs)
            {
                string plcId = st.Item1;
                string stId = st.Item2;
                int inBase = st.Item5;
                int outBase = st.Item6;

                cfg.Stations.Add(new StationConfig
                {
                    StationId = stId,
                    PlcId = plcId,
                    StationName = st.Item3,
                    SortOrder = st.Item4,
                    RackGroup = st.Item7,
                    Enable = true
                });

                cfg.IoMappings.Add(NewD(plcId, stId, "PLC_MissionRequest", inBase, IoDirection.PlcToSoftware, "PLC sends Pick/Drop request", "Single-stage: 0=None, 1=Pick, 2=Drop, 10=Error"));
                cfg.IoMappings.Add(NewD(plcId, stId, "PLC_ReadyTransfer", inBase + 1, IoDirection.PlcToSoftware, "PLC door/clamp ready confirmation", "Single-stage: 1=Allow Pick, 2=Allow Drop, 10=Error"));
                cfg.IoMappings.Add(NewD(plcId, stId, "PLC_MissionCompleted", inBase + 2, IoDirection.PlcToSoftware, "PLC sensor completion result", "Single-stage: 1=PLC Eval Failed, 2=Success"));
                cfg.IoMappings.Add(NewD(plcId, stId, "AGV_Transfer", outBase, IoDirection.SoftwareToPlc, "Shared request/completed transfer register", "Multi-stage shared: Stage1 Req(1=Pick,4=Drop) -> Stage2 Done(3=Pick,6=Drop) -> Reset(0)"));
                cfg.IoMappings.Add(NewD(plcId, stId, "Mission_Feedback", outBase + 1, IoDirection.SoftwareToPlc, "Assigned AGV ID or AGV/Software fault", "Single-stage: 0=None, 1=AGV1, 2=AGV2, 3=AGV3, 10=Fault"));
            }

            cfg.ValueDefinitions.AddRange(new[]
            {
                NewVal("PLC_MissionRequest",   "0",  "Idle / Reset",                       "No mission",                         "Wait for rising edge 0->1/2",                        "Idle"),
                NewVal("PLC_MissionRequest",   "1",  "Request",                            "Pick request",                       "Dispatch Pick with Q1PICKcopy",                      "TaskCreating"),
                NewVal("PLC_MissionRequest",   "2",  "Request",                            "Drop request",                       "Dispatch Drop with Q1PICKcopy",                      "TaskCreating"),
                NewVal("PLC_MissionRequest",   "10", "Any",                                "PLC request error",                  "Block new task; fault active cycle",                 "ErrorFaulted"),
                NewVal("PLC_ReadyTransfer",    "1",  "Door Permission",                    "Allow AGV Pick",                     "Confirm direction Pick & trigger task",              "Transferring"),
                NewVal("PLC_ReadyTransfer",    "2",  "Door Permission",                    "Allow AGV Drop",                     "Confirm direction Drop & trigger task",              "Transferring"),
                NewVal("PLC_ReadyTransfer",    "10", "Door Permission / Active",           "PLC door/clamp error",               "Set AGV_Transfer=0, Mission_Feedback=10",            "ErrorFaulted"),
                NewVal("PLC_MissionCompleted", "1",  "Completion Verify",                  "PLC Evaluation Failed (Type A)",     "Log PLC Eval Failed; reset 0/0 if not fault-latched","ResettingPlcFailed"),
                NewVal("PLC_MissionCompleted", "2",  "Completion Verify",                  "PLC Completed Success",              "Log success; reset AGV_Transfer=0, Mission_Feedback=0","ResettingSuccess"),
                NewVal("AGV_Transfer",         "0",  "Idle / Reset / Fault",               "No request / Reset / Fault",         "Write 0 on completion or fault",                     "Idle / ErrorFaulted"),
                NewVal("AGV_Transfer",         "1",  "Stage 1: AGV_RequestTransfer (Pick)","Request open door/clamp for Pick",   "Write 1 only when AGV arrives at door for Pick",     "WaitingPlcReady"),
                NewVal("AGV_Transfer",         "4",  "Stage 1: AGV_RequestTransfer (Drop)","Request open door/clamp for Drop",   "Write 4 only when AGV arrives at door for Drop",     "WaitingPlcReady"),
                NewVal("AGV_Transfer",         "3",  "Stage 2: AGV_TransferCompleted(Pick)","AGV Pick completed and exited",     "Write 3 only after verified exit from station zone", "WaitingPlcCompleted"),
                NewVal("AGV_Transfer",         "6",  "Stage 2: AGV_TransferCompleted(Drop)","AGV Drop completed and exited",     "Write 6 only after verified exit from station zone", "WaitingPlcCompleted"),
                NewVal("Mission_Feedback",     "0",  "Idle / Reset",                       "No AGV assigned / Reset",            "Default or after valid reset",                       "Idle"),
                NewVal("Mission_Feedback",     "1",  "Assigned",                           "AGV1 assigned by RCS",               "Write 1 after RCS confirms AGV1",                    "AgvArrivingAtDoor"),
                NewVal("Mission_Feedback",     "2",  "Assigned",                           "AGV2 assigned by RCS",               "Write 2 after RCS confirms AGV2",                    "AgvArrivingAtDoor"),
                NewVal("Mission_Feedback",     "3",  "Assigned",                           "AGV3 assigned by RCS",               "Write 3 after RCS confirms AGV3",                    "AgvArrivingAtDoor"),
                NewVal("Mission_Feedback",     "10", "AGV/Software Fault (Type B)",        "AGV or Software fault latched",      "Write 10 with AGV_Transfer=0; hold until Op Reset",  "ErrorFaulted")
            });

            return cfg;
        }

        private static IoSignalDefinition NewD(string plcId, string stationId, string signalName, int addr, IoDirection dir, string desc, string ctx)
        {
            return new IoSignalDefinition
            {
                PlcId = plcId,
                StationId = stationId,
                SignalName = signalName,
                Address = "D" + addr,
                DeviceType = "D",
                NumericAddress = addr,
                DataType = IoDataType.Int16,
                Direction = dir,
                Description = desc,
                ValueContext = ctx,
                Enable = true
            };
        }

        private static ValueDefinition NewVal(string signal, string val, string stage, string desc, string action, string state)
        {
            return new ValueDefinition
            {
                SignalName = signal,
                Value = val,
                HandshakeStage = stage,
                Description = desc,
                HandlingAction = action,
                CorrespondingState = state
            };
        }

        #region OpenXML Reader & 6-Layer Validator

        private Dictionary<string, List<Dictionary<string, string>>> ReadAllSheets(Package package)
        {
            var docRel = package.GetRelationshipsByType(RelTypeOfficeDoc).FirstOrDefault();
            if (docRel == null)
                throw new InvalidDataException("Invalid .xlsx file: missing officeDocument relationship.");

            Uri workbookUri = ResolvePartUri(new Uri("/", UriKind.Relative), docRel.TargetUri);
            var workbookPart = package.GetPart(workbookUri);
            var wbDoc = LoadXml(workbookPart);

            var relMap = workbookPart.GetRelationships()
                .ToDictionary(r => r.Id, r => ResolvePartUri(workbookUri, r.TargetUri), StringComparer.Ordinal);

            var sharedStrings = new List<string>();
            var sstRel = workbookPart.GetRelationshipsByType(RelTypeSharedStrings).FirstOrDefault();
            if (sstRel != null)
            {
                Uri sstUri = ResolvePartUri(workbookUri, sstRel.TargetUri);
                if (package.PartExists(sstUri))
                {
                    var sstDoc = LoadXml(package.GetPart(sstUri));
                    foreach (var si in sstDoc.Root.Elements(NsMain + "si"))
                    {
                        string text = string.Concat(si.Descendants(NsMain + "t").Select(t => t.Value));
                        sharedStrings.Add(text);
                    }
                }
            }

            var result = new Dictionary<string, List<Dictionary<string, string>>>(StringComparer.OrdinalIgnoreCase);
            var sheetsEl = wbDoc.Root.Element(NsMain + "sheets");
            if (sheetsEl == null) return result;

            foreach (var sheetEl in sheetsEl.Elements(NsMain + "sheet"))
            {
                string name = (string)sheetEl.Attribute("name");
                string rId = (string)sheetEl.Attribute(NsRel + "id");
                if (string.IsNullOrEmpty(name) || string.IsNullOrEmpty(rId)) continue;

                Uri sheetUri;
                if (!relMap.TryGetValue(rId, out sheetUri) || !package.PartExists(sheetUri)) continue;

                var sheetDoc = LoadXml(package.GetPart(sheetUri));
                result[name] = ParseWorksheetRows(sheetDoc, sharedStrings);
            }

            return result;
        }

        private static List<Dictionary<string, string>> ParseWorksheetRows(XDocument sheetDoc, List<string> sharedStrings)
        {
            var rowsOut = new List<Dictionary<string, string>>();
            var sheetData = sheetDoc.Root.Element(NsMain + "sheetData");
            if (sheetData == null) return rowsOut;

            var rowElements = sheetData.Elements(NsMain + "row").ToList();
            if (rowElements.Count == 0) return rowsOut;

            var headerCells = ReadRowCells(rowElements[0], sharedStrings);
            var headersByCol = new Dictionary<int, string>();
            foreach (var kv in headerCells)
            {
                if (!string.IsNullOrWhiteSpace(kv.Value))
                    headersByCol[kv.Key] = kv.Value.Trim();
            }

            for (int r = 1; r < rowElements.Count; r++)
            {
                var cellMap = ReadRowCells(rowElements[r], sharedStrings);
                if (cellMap.Count == 0 || cellMap.Values.All(string.IsNullOrWhiteSpace))
                    continue;

                var rowDict = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                foreach (var h in headersByCol)
                {
                    string val;
                    cellMap.TryGetValue(h.Key, out val);
                    rowDict[h.Value] = val != null ? val.Trim() : string.Empty;
                }
                rowDict["__ExcelRow"] = ((string)rowElements[r].Attribute("r")) ?? (r + 1).ToString(CultureInfo.InvariantCulture);
                rowsOut.Add(rowDict);
            }

            return rowsOut;
        }

        private static Dictionary<int, string> ReadRowCells(XElement rowEl, List<string> sharedStrings)
        {
            var cells = new Dictionary<int, string>();
            int fallbackCol = 0;

            foreach (var c in rowEl.Elements(NsMain + "c"))
            {
                string cellRef = (string)c.Attribute("r");
                int colIdx = !string.IsNullOrEmpty(cellRef) ? ParseColumnIndex(cellRef) : fallbackCol;
                fallbackCol = colIdx + 1;

                string type = (string)c.Attribute("t");
                string val = string.Empty;

                if (type == "inlineStr")
                {
                    var isEl = c.Element(NsMain + "is");
                    if (isEl != null)
                        val = string.Concat(isEl.Descendants(NsMain + "t").Select(t => t.Value));
                }
                else
                {
                    var vEl = c.Element(NsMain + "v");
                    string raw = vEl != null ? vEl.Value : string.Empty;
                    if (type == "s")
                    {
                        int idx;
                        if (int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out idx) &&
                            idx >= 0 && idx < sharedStrings.Count)
                        {
                            val = sharedStrings[idx];
                        }
                    }
                    else if (type == "b")
                    {
                        val = (raw == "1" || string.Equals(raw, "true", StringComparison.OrdinalIgnoreCase)) ? "TRUE" : "FALSE";
                    }
                    else
                    {
                        val = raw;
                    }
                }

                cells[colIdx] = val;
            }

            return cells;
        }

        private static int ParseColumnIndex(string cellRef)
        {
            int col = 0;
            for (int i = 0; i < cellRef.Length; i++)
            {
                char ch = char.ToUpperInvariant(cellRef[i]);
                if (ch >= 'A' && ch <= 'Z')
                {
                    col = (col * 26) + (ch - 'A' + 1);
                }
                else
                {
                    break;
                }
            }
            return Math.Max(0, col - 1);
        }

        private PlcIoConfiguration ParseAndValidate(Dictionary<string, List<Dictionary<string, string>>> sheets)
        {
            var errors = new List<ConfigValidationError>();
            var cfg = new PlcIoConfiguration();

            string[] requiredSheets = { "PLC_Config", "Station_Config", "IO_Mapping", "Value_Definitions" };
            foreach (var req in requiredSheets)
            {
                if (!sheets.ContainsKey(req))
                    errors.Add(new ConfigValidationError { Source = req, Message = "Missing required worksheet '" + req + "'." });
            }

            if (errors.Count > 0)
                throw new ConfigurationValidationException("PlcIoConfig.xlsx structure validation failed.", errors);

            // 1. PLC_Config
            var plcIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var row in sheets["PLC_Config"])
            {
                int rowNum = ParseRowNum(row);
                string plcId = Get(row, "PLC_ID");
                string plcName = Get(row, "PLC_Name");
                string protocol = Get(row, "Protocol");
                string ipStr = Get(row, "IP");

                if (string.IsNullOrWhiteSpace(plcId))
                    errors.Add(Err("PLC_Config", rowNum, "PLC_ID", "PLC_ID is required."));
                else if (!plcIds.Add(plcId))
                    errors.Add(Err("PLC_Config", rowNum, "PLC_ID", "Duplicate PLC_ID '" + plcId + "'."));

                IPAddress parsedIp;
                if (!IPAddress.TryParse(ipStr, out parsedIp) || parsedIp.AddressFamily != System.Net.Sockets.AddressFamily.InterNetwork)
                    errors.Add(Err("PLC_Config", rowNum, "IP", "Invalid IPv4 address '" + ipStr + "'."));

                int port;
                if (!int.TryParse(Get(row, "Port"), out port) || port < 1 || port > 65535)
                    errors.Add(Err("PLC_Config", rowNum, "Port", "Port must be 1..65535."));

                int netNo;
                if (!int.TryParse(Get(row, "NetworkNo"), out netNo) || netNo < 0 || netNo > 255)
                    errors.Add(Err("PLC_Config", rowNum, "NetworkNo", "NetworkNo must be 0..255."));

                int pcNo;
                if (!int.TryParse(Get(row, "PcNo"), out pcNo) || pcNo < 0 || pcNo > 255)
                    errors.Add(Err("PLC_Config", rowNum, "PcNo", "PcNo must be 0..255."));

                int connTimeout;
                if (!int.TryParse(Get(row, "ConnectionTimeoutMs"), out connTimeout) || connTimeout < 500)
                    errors.Add(Err("PLC_Config", rowNum, "ConnectionTimeoutMs", "ConnectionTimeoutMs must be >= 500."));

                int pollMs;
                if (!int.TryParse(Get(row, "PollingIntervalMs"), out pollMs) || pollMs < 50)
                    errors.Add(Err("PLC_Config", rowNum, "PollingIntervalMs", "PollingIntervalMs must be >= 50."));

                int reconnectMs;
                if (!int.TryParse(Get(row, "ReconnectDelayMs"), out reconnectMs) || reconnectMs < 500)
                    errors.Add(Err("PLC_Config", rowNum, "ReconnectDelayMs", "ReconnectDelayMs must be >= 500."));

                bool enable;
                if (!TryParseBool(Get(row, "Enable"), out enable))
                    errors.Add(Err("PLC_Config", rowNum, "Enable", "Enable must be TRUE or FALSE."));

                int agvTimeoutSec;
                if (int.TryParse(Get(row, "AgvWaitTimeoutSec"), out agvTimeoutSec) && agvTimeoutSec > 0)
                    cfg.AgvWaitTimeoutSec = agvTimeoutSec;

                int plcTimeoutSec;
                if (int.TryParse(Get(row, "PlcWaitTimeoutSec"), out plcTimeoutSec) && plcTimeoutSec > 0)
                    cfg.PlcWaitTimeoutSec = plcTimeoutSec;

                cfg.Plcs.Add(new PlcConfig
                {
                    PlcId = plcId,
                    PlcName = plcName,
                    Protocol = string.IsNullOrWhiteSpace(protocol) ? "MC_3E_BINARY" : protocol,
                    IpAddress = ipStr,
                    Port = port,
                    NetworkNo = (byte)netNo,
                    PcNo = (byte)pcNo,
                    ConnectionTimeoutMs = connTimeout,
                    PollingIntervalMs = pollMs,
                    ReconnectDelayMs = reconnectMs,
                    Enable = enable
                });
            }

            // 2. Station_Config
            var stationKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var row in sheets["Station_Config"])
            {
                int rowNum = ParseRowNum(row);
                string stationId = Get(row, "Station_ID");
                string plcId = Get(row, "PLC_ID");
                string stationName = Get(row, "Station_Name");

                if (string.IsNullOrWhiteSpace(stationId))
                    errors.Add(Err("Station_Config", rowNum, "Station_ID", "Station_ID is required."));
                if (string.Equals(stationId, "SYSTEM", StringComparison.OrdinalIgnoreCase))
                    errors.Add(Err("Station_Config", rowNum, "Station_ID", "'SYSTEM' is reserved and cannot be used as a Station_ID."));
                if (string.IsNullOrWhiteSpace(plcId) || !plcIds.Contains(plcId))
                    errors.Add(Err("Station_Config", rowNum, "PLC_ID", "PLC_ID '" + plcId + "' does not exist in PLC_Config."));

                string key = plcId + "::" + stationId;
                if (!string.IsNullOrWhiteSpace(plcId) && !string.IsNullOrWhiteSpace(stationId) && !stationKeys.Add(key))
                    errors.Add(Err("Station_Config", rowNum, "Station_ID", "Duplicate station '" + key + "'."));

                int sortOrder = 0;
                string sortStr = Get(row, "SortOrder");
                if (!string.IsNullOrWhiteSpace(sortStr)) int.TryParse(sortStr, out sortOrder);

                int rackGroup = 0;
                string rackGroupStr = Get(row, "RackGroup");
                if (!string.IsNullOrWhiteSpace(rackGroupStr)) int.TryParse(rackGroupStr, out rackGroup);

                bool enable;
                if (!TryParseBool(Get(row, "Enable"), out enable))
                    errors.Add(Err("Station_Config", rowNum, "Enable", "Enable must be TRUE or FALSE."));

                cfg.Stations.Add(new StationConfig
                {
                    StationId = stationId,
                    PlcId = plcId,
                    StationName = stationName,
                    SortOrder = sortOrder,
                    RackGroup = rackGroup,
                    Enable = enable
                });
            }

            // 3. Value_Definitions (read before IO_Mapping completeness cross-check)
            var definedSignals = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var row in sheets["Value_Definitions"])
            {
                int rowNum = ParseRowNum(row);
                string signalName = Get(row, "Signal_Name");
                string value = Get(row, "Value");
                if (string.IsNullOrWhiteSpace(signalName))
                    errors.Add(Err("Value_Definitions", rowNum, "Signal_Name", "Signal_Name is required."));
                else
                    definedSignals.Add(signalName);

                if (string.IsNullOrWhiteSpace(value))
                    errors.Add(Err("Value_Definitions", rowNum, "Value", "Value is required."));

                cfg.ValueDefinitions.Add(new ValueDefinition
                {
                    SignalName = signalName,
                    Value = value,
                    HandshakeStage = Get(row, "Handshake_Stage"),
                    Description = Get(row, "Description"),
                    HandlingAction = Get(row, "Handling_Action"),
                    CorrespondingState = Get(row, "Corresponding_State")
                });
            }

            // 4. IO_Mapping
            var addrKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var signalsPerStation = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);

            foreach (var row in sheets["IO_Mapping"])
            {
                int rowNum = ParseRowNum(row);
                string plcId = Get(row, "PLC_ID");
                string stationId = Get(row, "Station_ID");
                string signalName = Get(row, "Signal_Name");
                string address = Get(row, "Address");
                string dataTypeStr = Get(row, "DataType");
                string dirStr = Get(row, "Direction");

                string stKey = plcId + "::" + stationId;
                if (!stationKeys.Contains(stKey))
                    errors.Add(Err("IO_Mapping", rowNum, "Station_ID", "Station '" + stKey + "' not found in Station_Config."));

                string devType;
                int numAddr;
                if (!TryParsePlcAddress(address, out devType, out numAddr))
                {
                    errors.Add(Err("IO_Mapping", rowNum, "Address", "Invalid Mitsubishi address '" + address + "'. Expected D/W/M/X/Y + non-negative integer."));
                }
                else
                {
                    string uniqueAddrKey = plcId + "::" + devType + numAddr.ToString(CultureInfo.InvariantCulture);
                    if (!addrKeys.Add(uniqueAddrKey))
                        errors.Add(Err("IO_Mapping", rowNum, "Address", "Duplicate address '" + address + "' within PLC '" + plcId + "'."));

                    IoDataType parsedDt;
                    if (!TryParseDataType(dataTypeStr, out parsedDt))
                    {
                        errors.Add(Err("IO_Mapping", rowNum, "DataType", "Unsupported DataType '" + dataTypeStr + "'. Use INT or BOOL."));
                    }
                    else
                    {
                        bool isWordDevice = devType == "D" || devType == "W";
                        if (isWordDevice && parsedDt != IoDataType.Int16)
                            errors.Add(Err("IO_Mapping", rowNum, "DataType", "Word device '" + address + "' must use DataType INT."));
                        if (!isWordDevice && parsedDt != IoDataType.Bool)
                            errors.Add(Err("IO_Mapping", rowNum, "DataType", "Bit device '" + address + "' must use DataType BOOL."));
                    }

                    IoDirection parsedDir;
                    if (!TryParseDirection(dirStr, out parsedDir))
                    {
                        errors.Add(Err("IO_Mapping", rowNum, "Direction", "Invalid Direction '" + dirStr + "'. Use PLC_TO_SW or SW_TO_PLC."));
                    }
                    else
                    {
                        if (devType == "X" && parsedDir == IoDirection.SoftwareToPlc)
                            errors.Add(Err("IO_Mapping", rowNum, "Direction", "Hardware input 'X' cannot have Direction SW_TO_PLC."));

                        if ((signalName == "PLC_MissionRequest" || signalName == "PLC_ReadyTransfer" || signalName == "PLC_MissionCompleted") &&
                            parsedDir != IoDirection.PlcToSoftware)
                        {
                            errors.Add(Err("IO_Mapping", rowNum, "Direction", signalName + " must have Direction PLC_TO_SW."));
                        }
                        if ((signalName == "AGV_Transfer" || signalName == "Mission_Feedback") &&
                            parsedDir != IoDirection.SoftwareToPlc)
                        {
                            errors.Add(Err("IO_Mapping", rowNum, "Direction", signalName + " must have Direction SW_TO_PLC."));
                        }
                    }

                    bool enable;
                    if (!TryParseBool(Get(row, "Enable"), out enable))
                        errors.Add(Err("IO_Mapping", rowNum, "Enable", "Enable must be TRUE or FALSE."));

                    if (!definedSignals.Contains(signalName))
                        errors.Add(Err("IO_Mapping", rowNum, "Signal_Name", "Signal '" + signalName + "' is missing from Value_Definitions."));

                    if (enable)
                    {
                        HashSet<string> set;
                        if (!signalsPerStation.TryGetValue(stKey, out set))
                        {
                            set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                            signalsPerStation[stKey] = set;
                        }
                        set.Add(signalName);
                    }

                    IoDataType dtFinal;
                    TryParseDataType(dataTypeStr, out dtFinal);
                    IoDirection dirFinal;
                    TryParseDirection(dirStr, out dirFinal);

                    cfg.IoMappings.Add(new IoSignalDefinition
                    {
                        PlcId = plcId,
                        StationId = stationId,
                        SignalName = signalName,
                        Address = address.ToUpperInvariant(),
                        DeviceType = devType,
                        NumericAddress = numAddr,
                        DataType = dtFinal,
                        Direction = dirFinal,
                        Description = Get(row, "Description"),
                        ValueContext = Get(row, "Value_Context"),
                        Enable = enable
                    });
                }
            }

            // 5. Completeness check for enabled PLCs/Stations (5 mandatory D signals per enabled station; NO M9200 required)
            var enabledPlcs = new HashSet<string>(cfg.Plcs.Where(p => p.Enable).Select(p => p.PlcId), StringComparer.OrdinalIgnoreCase);
            foreach (var st in cfg.Stations)
            {
                if (!st.Enable || !enabledPlcs.Contains(st.PlcId)) continue;
                string stKey = st.PlcId + "::" + st.StationId;
                HashSet<string> mapped;
                signalsPerStation.TryGetValue(stKey, out mapped);

                foreach (var reqSignal in MandatorySignals)
                {
                    if (mapped == null || !mapped.Contains(reqSignal))
                    {
                        errors.Add(Err("IO_Mapping", 0, reqSignal, "Enabled station '" + stKey + "' is missing required signal '" + reqSignal + "'."));
                    }
                }
            }

            if (errors.Count > 0)
                throw new ConfigurationValidationException("PlcIoConfig.xlsx failed validation with " + errors.Count + " error(s).", errors);

            return cfg;
        }

        private sealed class SheetDef
        {
            public string Name { get; set; }
            public XDocument Xml { get; set; }
        }

        private List<SheetDef> BuildSheetData(PlcIoConfiguration cfg, Func<string, int> intern)
        {
            var plcRows = new List<object[]>
            {
                new object[] { "PLC_ID", "PLC_Name", "Protocol", "IP", "Port", "NetworkNo", "PcNo", "ConnectionTimeoutMs", "PollingIntervalMs", "ReconnectDelayMs", "Enable", "AgvWaitTimeoutSec", "PlcWaitTimeoutSec" }
            };
            foreach (var p in cfg.Plcs)
            {
                plcRows.Add(new object[] { p.PlcId, p.PlcName, p.Protocol, p.IpAddress, p.Port, (int)p.NetworkNo, (int)p.PcNo, p.ConnectionTimeoutMs, p.PollingIntervalMs, p.ReconnectDelayMs, p.Enable, cfg.AgvWaitTimeoutSec, cfg.PlcWaitTimeoutSec });
            }

            var stRows = new List<object[]>
            {
                new object[] { "Station_ID", "PLC_ID", "Station_Name", "SortOrder", "RackGroup", "Enable" }
            };
            foreach (var s in cfg.Stations)
            {
                stRows.Add(new object[] { s.StationId, s.PlcId, s.StationName, s.SortOrder, s.RackGroup, s.Enable });
            }

            var ioRows = new List<object[]>
            {
                new object[] { "PLC_ID", "Station_ID", "Signal_Name", "Address", "DataType", "Direction", "Description", "Value_Context", "Enable" }
            };
            foreach (var io in cfg.IoMappings)
            {
                ioRows.Add(new object[]
                {
                    io.PlcId,
                    io.StationId,
                    io.SignalName,
                    io.Address,
                    io.DataType == IoDataType.Int16 ? "INT" : "BOOL",
                    io.Direction == IoDirection.PlcToSoftware ? "PLC_TO_SW" : "SW_TO_PLC",
                    io.Description,
                    io.ValueContext,
                    io.Enable
                });
            }

            var valRows = new List<object[]>
            {
                new object[] { "Signal_Name", "Value", "Handshake_Stage", "Description", "Handling_Action", "Corresponding_State" }
            };
            foreach (var v in cfg.ValueDefinitions)
            {
                valRows.Add(new object[] { v.SignalName, v.Value, v.HandshakeStage, v.Description, v.HandlingAction, v.CorrespondingState });
            }

            return new List<SheetDef>
            {
                new SheetDef { Name = "PLC_Config", Xml = BuildWorksheetXml(plcRows, intern) },
                new SheetDef { Name = "Station_Config", Xml = BuildWorksheetXml(stRows, intern) },
                new SheetDef { Name = "IO_Mapping", Xml = BuildWorksheetXml(ioRows, intern) },
                new SheetDef { Name = "Value_Definitions", Xml = BuildWorksheetXml(valRows, intern) }
            };
        }

        private static XDocument BuildWorksheetXml(List<object[]> rows, Func<string, int> intern)
        {
            var sheetData = new XElement(NsMain + "sheetData");
            for (int r = 0; r < rows.Count; r++)
            {
                int rowNum = r + 1;
                var rowEl = new XElement(NsMain + "row", new XAttribute("r", rowNum.ToString(CultureInfo.InvariantCulture)));
                var cells = rows[r];
                for (int c = 0; c < cells.Length; c++)
                {
                    string cellRef = ToColumnName(c) + rowNum.ToString(CultureInfo.InvariantCulture);
                    object val = cells[c];
                    XElement cellEl;

                    if (val is int)
                    {
                        cellEl = new XElement(NsMain + "c",
                            new XAttribute("r", cellRef),
                            new XElement(NsMain + "v", ((int)val).ToString(CultureInfo.InvariantCulture)));
                    }
                    else if (val is bool)
                    {
                        cellEl = new XElement(NsMain + "c",
                            new XAttribute("r", cellRef),
                            new XAttribute("t", "b"),
                            new XElement(NsMain + "v", (bool)val ? "1" : "0"));
                    }
                    else
                    {
                        int sIdx = intern(Convert.ToString(val, CultureInfo.InvariantCulture));
                        cellEl = new XElement(NsMain + "c",
                            new XAttribute("r", cellRef),
                            new XAttribute("t", "s"),
                            new XElement(NsMain + "v", sIdx.ToString(CultureInfo.InvariantCulture)));
                    }

                    if (r == 0)
                        cellEl.Add(new XAttribute("s", "1")); // Bold header style

                    rowEl.Add(cellEl);
                }
                sheetData.Add(rowEl);
            }

            return new XDocument(
                new XDeclaration("1.0", "utf-8", "yes"),
                new XElement(NsMain + "worksheet", sheetData));
        }

        private static XDocument BuildSharedStringsXml(List<string> strings)
        {
            var sst = new XElement(NsMain + "sst",
                new XAttribute("count", strings.Count.ToString(CultureInfo.InvariantCulture)),
                new XAttribute("uniqueCount", strings.Count.ToString(CultureInfo.InvariantCulture)));

            foreach (var s in strings)
            {
                sst.Add(new XElement(NsMain + "si", new XElement(NsMain + "t", s ?? string.Empty)));
            }

            return new XDocument(new XDeclaration("1.0", "utf-8", "yes"), sst);
        }

        private static XDocument BuildStylesXml()
        {
            return new XDocument(
                new XDeclaration("1.0", "utf-8", "yes"),
                new XElement(NsMain + "styleSheet",
                    new XElement(NsMain + "fonts", new XAttribute("count", "2"),
                        new XElement(NsMain + "font", new XElement(NsMain + "sz", new XAttribute("val", "11")), new XElement(NsMain + "name", new XAttribute("val", "Calibri"))),
                        new XElement(NsMain + "font", new XElement(NsMain + "b"), new XElement(NsMain + "sz", new XAttribute("val", "11")), new XElement(NsMain + "name", new XAttribute("val", "Calibri")))),
                    new XElement(NsMain + "fills", new XAttribute("count", "3"),
                        new XElement(NsMain + "fill", new XElement(NsMain + "patternFill", new XAttribute("patternType", "none"))),
                        new XElement(NsMain + "fill", new XElement(NsMain + "patternFill", new XAttribute("patternType", "gray125"))),
                        new XElement(NsMain + "fill", new XElement(NsMain + "patternFill", new XAttribute("patternType", "solid"), new XElement(NsMain + "fgColor", new XAttribute("rgb", "FFD9E1F2"))))),
                    new XElement(NsMain + "borders", new XAttribute("count", "1"),
                        new XElement(NsMain + "border")),
                    new XElement(NsMain + "cellStyleXfs", new XAttribute("count", "1"),
                        new XElement(NsMain + "xf", new XAttribute("numFmtId", "0"), new XAttribute("fontId", "0"), new XAttribute("fillId", "0"), new XAttribute("borderId", "0"))),
                    new XElement(NsMain + "cellXfs", new XAttribute("count", "2"),
                        new XElement(NsMain + "xf", new XAttribute("numFmtId", "0"), new XAttribute("fontId", "0"), new XAttribute("fillId", "0"), new XAttribute("borderId", "0"), new XAttribute("xfId", "0")),
                        new XElement(NsMain + "xf", new XAttribute("numFmtId", "0"), new XAttribute("fontId", "1"), new XAttribute("fillId", "2"), new XAttribute("borderId", "0"), new XAttribute("xfId", "0"), new XAttribute("applyFont", "1"), new XAttribute("applyFill", "1")))));
        }

        private static string ToColumnName(int colIndex)
        {
            string name = string.Empty;
            int dividend = colIndex + 1;
            while (dividend > 0)
            {
                int modulo = (dividend - 1) % 26;
                name = Convert.ToChar('A' + modulo) + name;
                dividend = (dividend - modulo) / 26;
            }
            return name;
        }

        private static void WriteXmlPart(PackagePart part, XDocument doc)
        {
            using (var s = part.GetStream(FileMode.Create, FileAccess.Write))
            {
                doc.Save(s);
            }
        }

        private static XDocument LoadXml(PackagePart part)
        {
            using (var s = part.GetStream(FileMode.Open, FileAccess.Read))
            {
                return XDocument.Load(s);
            }
        }

        private static Uri ResolvePartUri(Uri sourceUri, Uri targetUri)
        {
            string target = targetUri.OriginalString;
            if (target.StartsWith("/", StringComparison.Ordinal))
                return new Uri(target, UriKind.Relative);
            return PackUriHelper.ResolvePartUri(sourceUri, targetUri);
        }

        private static string Get(Dictionary<string, string> row, string key)
        {
            string v;
            return row.TryGetValue(key, out v) ? (v ?? string.Empty).Trim() : string.Empty;
        }

        private static int ParseRowNum(Dictionary<string, string> row)
        {
            int n;
            return int.TryParse(Get(row, "__ExcelRow"), out n) ? n : 0;
        }

        private static ConfigValidationError Err(string source, int row, string field, string msg)
        {
            return new ConfigValidationError { Source = source, RowNumber = row, Field = field, Message = msg };
        }

        private static bool TryParseBool(string text, out bool value)
        {
            value = false;
            if (string.IsNullOrWhiteSpace(text)) return false;
            string t = text.Trim();
            if (string.Equals(t, "TRUE", StringComparison.OrdinalIgnoreCase) || t == "1" || string.Equals(t, "YES", StringComparison.OrdinalIgnoreCase))
            {
                value = true;
                return true;
            }
            if (string.Equals(t, "FALSE", StringComparison.OrdinalIgnoreCase) || t == "0" || string.Equals(t, "NO", StringComparison.OrdinalIgnoreCase))
            {
                value = false;
                return true;
            }
            return false;
        }

        private static bool TryParsePlcAddress(string addr, out string deviceType, out int numAddr)
        {
            deviceType = null;
            numAddr = -1;
            if (string.IsNullOrWhiteSpace(addr)) return false;

            var m = Regex.Match(addr.Trim().ToUpperInvariant(), "^(D|W|M|X|Y)(\\d+)$");
            if (!m.Success) return false;
            deviceType = m.Groups[1].Value;
            return int.TryParse(m.Groups[2].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out numAddr) && numAddr >= 0;
        }

        private static bool TryParseDataType(string text, out IoDataType dataType)
        {
            dataType = IoDataType.Int16;
            if (string.Equals(text, "INT", StringComparison.OrdinalIgnoreCase) || string.Equals(text, "INT16", StringComparison.OrdinalIgnoreCase))
            {
                dataType = IoDataType.Int16;
                return true;
            }
            if (string.Equals(text, "BOOL", StringComparison.OrdinalIgnoreCase))
            {
                dataType = IoDataType.Bool;
                return true;
            }
            return false;
        }

        private static bool TryParseDirection(string text, out IoDirection direction)
        {
            direction = IoDirection.PlcToSoftware;
            if (string.Equals(text, "PLC_TO_SW", StringComparison.OrdinalIgnoreCase))
            {
                direction = IoDirection.PlcToSoftware;
                return true;
            }
            if (string.Equals(text, "SW_TO_PLC", StringComparison.OrdinalIgnoreCase))
            {
                direction = IoDirection.SoftwareToPlc;
                return true;
            }
            return false;
        }

        #endregion
    }
}
