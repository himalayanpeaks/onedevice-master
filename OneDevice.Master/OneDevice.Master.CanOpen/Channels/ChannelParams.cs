using OneDevice.Master.Abstract.Channels;

namespace OneDevice.Master.CanOpen.Channels
{
    /// <summary>Parameters of one channel = one CANopen node-ID.</summary>
    public class ChannelParams : CommonChannelParams
    {
        public ChannelParams(string name) : base(name)
        {
        }
    }
}
