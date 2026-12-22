using MouseLens.Core.Hid;
using MouseLens.Core.Models;

namespace MouseLens.Core.Protocols;

public interface IMouseProtocolAdapter
{
    string Name { get; }
    bool CanHandle(IReadOnlyList<HidDeviceInfo> interfaces, DeviceRegistryEntry? registryEntry);
    bool TryReadState(IReadOnlyList<HidDeviceInfo> interfaces, MouseDeviceState state);
    bool TryApplySettings(IReadOnlyList<HidDeviceInfo> interfaces, MouseDeviceState currentState, MouseSettingsPatch patch, out string message);
}
