using System;
using System.Collections.Generic;
using System.Linq;

namespace AgvInterface.Core.Models
{
    public class ConfigValidationError
    {
        public string Source { get; set; }
        public int RowNumber { get; set; }
        public string Field { get; set; }
        public string Message { get; set; }

        public override string ToString()
        {
            string rowPart = RowNumber > 0 ? "Row " + RowNumber + " | " : string.Empty;
            string fieldPart = !string.IsNullOrEmpty(Field) ? "[" + Field + "] " : string.Empty;
            return Source + " | " + rowPart + fieldPart + Message;
        }
    }

    public class ConfigurationValidationException : Exception
    {
        public IReadOnlyList<ConfigValidationError> Errors { get; }

        public ConfigurationValidationException(string summary, IEnumerable<ConfigValidationError> errors)
            : base(BuildMessage(summary, errors))
        {
            Errors = (errors ?? Enumerable.Empty<ConfigValidationError>()).ToList().AsReadOnly();
        }

        private static string BuildMessage(string summary, IEnumerable<ConfigValidationError> errors)
        {
            var list = errors != null ? errors.ToList() : new List<ConfigValidationError>();
            if (list.Count == 0) return summary ?? "Configuration validation failed.";
            return (summary ?? "Configuration validation failed.") + Environment.NewLine +
                   string.Join(Environment.NewLine, list.Select(e => " - " + e.ToString()));
        }
    }
}
