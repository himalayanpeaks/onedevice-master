using OneDevice.Master.Abstract.Channels;

namespace OneDevice.Master.CanOpen.Channels
{
    public class Channel : CommonChannel<ChannelParams>
    {
        public Channel(ChannelParams parameters) : base(parameters)
        {
        }
    }
}
