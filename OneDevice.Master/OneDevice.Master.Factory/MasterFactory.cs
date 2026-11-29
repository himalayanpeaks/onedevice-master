using DeviceDescriptor.IoLink;
using OneDevice.Framework.Libs.Validator;
using OneDevice.Master.Abstract.Contracts;
using OneDevice.Master.IoLink;
using OneDevice.Master.IoLink.Products;

namespace OneDevice.Master.Factory
{
    public enum MasterType
    {
        TmgMaster2 = 0,
        /// <summary>Comtrol Ethernet IO-Link master (OPC UA + REST), see <see cref="IoLink.Products.Comtrol.ComtrolMaster" />.</summary>
        ComtrolMaster = 1,
    }
    public class MasterFactory
    {
        public static IMaster? CreateCommonMaster(MasterType masterType, IMasterHAL deviceHAL, Descriptor descriptor, IValidator? validator = null)
            => CreateIoLinkMaster(masterType, deviceHAL, descriptor, validator);

        public static Device? CreateIoLinkMaster(MasterType masterType, IMasterHAL deviceHAL, Descriptor descriptor, IValidator? validator = null)
        {
            switch (masterType)
            {
                case MasterType.TmgMaster2:
                    return new Device("master", validator ?? new ComportValidator(), deviceHAL, descriptor);
                case MasterType.ComtrolMaster:
                    // Init string: IP address of the master, optionally with the OPC UA port ("192.168.1.10:4840").
                    return new Device("master", validator ?? new IpAddressValidator(), deviceHAL, descriptor);
            }
            return null;
        }
    }
}
