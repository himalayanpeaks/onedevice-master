using OneDevice.Master.Abstract.Channels;

namespace OneDevice.Master.IoLink.Channels
{
    public class Channel : CommonChannel<ChannelParams>
    {
        public Channel(ChannelParams parameters) : base(parameters)
        {
        }
    }
}
