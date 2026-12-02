using AgvInterface.Core.Interfaces;
using AgvInterface.Core.Models;

namespace AgvInterface.Infrastructure.Configuration
{
    public class CompositeConfigurationProvider : IConfigurationProvider
    {
        private readonly ExcelIoConfigProvider _excelProvider;
        private readonly JsonRcsTaskConfigProvider _jsonProvider;

        public CompositeConfigurationProvider()
            : this(new ExcelIoConfigProvider(), new JsonRcsTaskConfigProvider())
        {
        }

        public CompositeConfigurationProvider(ExcelIoConfigProvider excelProvider, JsonRcsTaskConfigProvider jsonProvider)
        {
            _excelProvider = excelProvider;
            _jsonProvider = jsonProvider;
        }

        public PlcIoConfiguration LoadPlcIoConfig(string filePath) => _excelProvider.LoadPlcIoConfig(filePath);
        public void EnsureSamplePlcIoConfig(string filePath) => _excelProvider.EnsureSamplePlcIoConfig(filePath);
        public RcsTaskConfig LoadRcsTaskConfig(string filePath) => _jsonProvider.Load(filePath);
        public void SaveRcsTaskConfig(string filePath, RcsTaskConfig config) => _jsonProvider.Save(filePath, config);
    }
}
