using System;
using System.Collections.Generic;
using AgvInterface.Core.Models;

namespace AgvInterface.Core.Services
{
    /// <summary>
    /// Validates RcsTaskConfig and resolves station-specific Pick/Drop RunPoint
    /// without blocking shared TaskNo or shared TaskTemplate across stations.
    /// </summary>
    public static class RcsTaskConfigHelper
    {
        public static List<ConfigValidationError> Validate(RcsTaskConfig config, IEnumerable<StationConfig> enabledStations = null)
        {
            var errors = new List<ConfigValidationError>();
            if (config == null)
            {
                errors.Add(new ConfigValidationError { Source = "RcsTaskConfig", Message = "Configuration cannot be null." });
                return errors;
            }

            if (config.Connection == null)
            {
                errors.Add(new ConfigValidationError { Source = "RcsTaskConfig.Connection", Message = "Connection section is missing." });
            }
            else
            {
                if (string.IsNullOrWhiteSpace(config.Connection.Host))
                    errors.Add(new ConfigValidationError { Source = "RcsTaskConfig.Connection", Field = "Host", Message = "RCS Host is required." });
                if (config.Connection.Port < 1 || config.Connection.Port > 65535)
                    errors.Add(new ConfigValidationError { Source = "RcsTaskConfig.Connection", Field = "Port", Message = "RCS Port must be between 1 and 65535." });
                if (config.Connection.TimeoutMs < 500)
                    errors.Add(new ConfigValidationError { Source = "RcsTaskConfig.Connection", Field = "TimeoutMs", Message = "TimeoutMs must be >= 500." });
            }

            if (config.CallbackListener != null && config.CallbackListener.Enabled)
            {
                if (config.CallbackListener.Port < 1 || config.CallbackListener.Port > 65535)
                    errors.Add(new ConfigValidationError { Source = "RcsTaskConfig.CallbackListener", Field = "Port", Message = "Callback Port must be between 1 and 65535." });
                if (string.IsNullOrWhiteSpace(config.CallbackListener.CallbackPath) || !config.CallbackListener.CallbackPath.StartsWith("/"))
                    errors.Add(new ConfigValidationError { Source = "RcsTaskConfig.CallbackListener", Field = "CallbackPath", Message = "CallbackPath must start with '/'." });
                string ip = (config.CallbackListener.BindLanIp ?? string.Empty).Trim();
                if (string.Equals(ip, "localhost", StringComparison.OrdinalIgnoreCase) || ip == "127.0.0.1")
                    errors.Add(new ConfigValidationError { Source = "RcsTaskConfig.CallbackListener", Field = "BindLanIp", Message = "Do not use localhost or 127.0.0.1 for LAN callback listener." });
            }

            if (string.IsNullOrWhiteSpace(config.SharedTaskTemplate))
                errors.Add(new ConfigValidationError { Source = "RcsTaskConfig", Field = "SharedTaskTemplate", Message = "SharedTaskTemplate is required (e.g. Q1PICKcopy)." });

            if (config.Pick == null || string.IsNullOrWhiteSpace(config.Pick.TaskNo))
                errors.Add(new ConfigValidationError { Source = "RcsTaskConfig.Pick", Field = "TaskNo", Message = "Pick TaskNo is required." });

            if (config.Drop == null || string.IsNullOrWhiteSpace(config.Drop.TaskNo))
                errors.Add(new ConfigValidationError { Source = "RcsTaskConfig.Drop", Field = "TaskNo", Message = "Drop TaskNo is required." });

            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (config.StationRunPoints != null)
            {
                for (int i = 0; i < config.StationRunPoints.Count; i++)
                {
                    var item = config.StationRunPoints[i];
                    int row = i + 1;
                    if (item == null || string.IsNullOrWhiteSpace(item.PlcId) || string.IsNullOrWhiteSpace(item.StationId))
                    {
                        errors.Add(new ConfigValidationError { Source = "StationRunPoints", RowNumber = row, Message = "PlcId and StationId are required." });
                        continue;
                    }

                    string key = item.PlcId.Trim() + "::" + item.StationId.Trim();
                    if (!seen.Add(key))
                    {
                        errors.Add(new ConfigValidationError { Source = "StationRunPoints", RowNumber = row, Field = key, Message = "Duplicate StationRunPoint entry for " + key + "." });
                    }
                }
            }

            if (enabledStations != null)
            {
                foreach (var st in enabledStations)
                {
                    if (!st.Enable) continue;
                    string key = st.PlcId.Trim() + "::" + st.StationId.Trim();
                    if (!seen.Contains(key))
                    {
                        errors.Add(new ConfigValidationError
                        {
                            Source = "StationRunPoints",
                            Field = key,
                            Message = "Missing StationRunPoint entry for enabled station " + key + "."
                        });
                    }
                }
            }

            return errors;
        }

        public static string ResolveRunPoint(RcsTaskConfig config, string plcId, string stationId, TransferOperationType opType)
        {
            if (config == null) throw new ArgumentNullException(nameof(config));
            if (string.IsNullOrWhiteSpace(plcId)) throw new ArgumentException("PlcId is required.", nameof(plcId));
            if (string.IsNullOrWhiteSpace(stationId)) throw new ArgumentException("StationId is required.", nameof(stationId));

            StationRunPointConfig match = null;
            if (config.StationRunPoints != null)
            {
                for (int i = 0; i < config.StationRunPoints.Count; i++)
                {
                    var item = config.StationRunPoints[i];
                    if (item != null &&
                        string.Equals(item.PlcId?.Trim(), plcId.Trim(), StringComparison.OrdinalIgnoreCase) &&
                        string.Equals(item.StationId?.Trim(), stationId.Trim(), StringComparison.OrdinalIgnoreCase))
                    {
                        match = item;
                        break;
                    }
                }
            }

            if (match == null)
            {
                throw new InvalidOperationException("No StationRunPoint configured for " + plcId + "/" + stationId + ".");
            }

            string runPoint = opType == TransferOperationType.Pick ? match.PickRunPoint : match.DropRunPoint;
            if (string.IsNullOrWhiteSpace(runPoint))
            {
                runPoint = match.MapPositionCode;
            }
            if (string.IsNullOrWhiteSpace(runPoint))
            {
                throw new InvalidOperationException(opType + " RunPoint/MapPositionCode is not configured (empty) for " + plcId + "/" + stationId + ".");
            }

            return runPoint.Trim();
        }

        public static string ResolveMapPositionCode(RcsTaskConfig config, string plcId, string stationId)
        {
            if (config == null || config.StationRunPoints == null) return string.Empty;
            var match = config.StationRunPoints.Find(item =>
                item != null &&
                string.Equals(item.PlcId?.Trim(), plcId?.Trim(), StringComparison.OrdinalIgnoreCase) &&
                string.Equals(item.StationId?.Trim(), stationId?.Trim(), StringComparison.OrdinalIgnoreCase));
            if (match == null) return string.Empty;
            if (!string.IsNullOrWhiteSpace(match.MapPositionCode)) return match.MapPositionCode.Trim();
            if (!string.IsNullOrWhiteSpace(match.PickRunPoint)) return match.PickRunPoint.Trim();
            return !string.IsNullOrWhiteSpace(match.DropRunPoint) ? match.DropRunPoint.Trim() : string.Empty;
        }
    }
}
