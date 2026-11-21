using OneDevice.Module.Channel;

namespace OneDevice.Master.Abstract.Channels
{
    public class CommonChannel<TChannelParams> : BaseChannel<TChannelParams>
        where TChannelParams : CommonChannelParams
    {

        public CommonChannel(TChannelParams parameters) : base(parameters)
        {
        }

    }
}
