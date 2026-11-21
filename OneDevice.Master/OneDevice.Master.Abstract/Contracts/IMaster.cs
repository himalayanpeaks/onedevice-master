using OneDevice.Module.Function;

namespace OneDevice.Master.Abstract.Contracts
{
    public interface IMaster : IFunctions
    {
        public Definition.Error SelectSensorAtPort(int portNumber);
        public int ConnectSensor();
        public int DisconnectSensor();
        public Definition.Error UpdateDataFromSensor();
        public void UpdateDataFromAllSensors();
        public int ReadParameterFromSensor(string name, out string? value);
        public int ReadParameterFromSensor<T>(string name, out T? value);
        public int WriteParameterToSensor(string name, string value);
        public int WriteParameterToSensor<T>(string name, T value);
        public int WriteCommandToSensor(string name, string value);
        public int WriteCommandToSensor<T>(string name, T value);
        public new string GetErrorMessage(int errorCode);
        public string?[] GetAllParamsFromSensor();
    }
}
