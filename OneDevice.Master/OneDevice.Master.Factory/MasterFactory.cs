using DeviceDescriptor.IoLink;
using OneDevice.Framework.Libs.Validator;
using OneDevice.Master.Abstract.Contracts;
using OneDevice.Master.IoLink;
using OneDevice.Master.IoLink.Products;
using OneDevice.Master.CanOpen.Products;

namespace OneDevice.Master.Factory
{
    public enum MasterType
    {
        TmgMaster2 = 0,
        /// <summary>Comtrol Ethernet IO-Link master (OPC UA + REST), see <see cref="IoLink.Products.Comtrol.ComtrolMaster" />.</summary>
        ComtrolMaster = 1,
        /// <summary>
        ///     CANopen master on an Ixxat CAN adapter, see <see cref="CanOpen.Products.CanOpenMaster" />. The selected
        ///     channel (SelectSensorAtPort) is the node-ID.
        /// </summary>
        IxxatCanOpen = 2,
        /// <summary>
        ///     Lift Ethernet IO-Link master (STM32H753 + MAX14819, REST API), see
        ///     <see cref="IoLink.Products.LiftEthernet.LiftEthernetMaster" />.
        /// </summary>
        LiftEthernetMaster = 3,
        /// <summary>
        ///     Any IO-Link master with the IO-Link JSON Integration REST API, see
        ///     <see cref="IoLink.Products.JsonIntegration.JsonIntegrationMaster" />. Vendor differences come from a
        ///     <see cref="IoLink.Products.JsonIntegration.JsonIntegrationProfile" />.
        /// </summary>
        JsonIntegration = 4,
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
                case MasterType.LiftEthernetMaster:
                    // Init string: IP address of the master, optionally with the HTTP port ("192.168.10.2:80").
                    return new Device("master", validator ?? new IpAddressValidator(), deviceHAL, descriptor);
                case MasterType.JsonIntegration:
                    // Init string: IP address of the master, optionally with the HTTP port ("192.168.1.10:8080");
                    // http or https comes from the master's profile.
                    return new Device("master", validator ?? new IpAddressValidator(), deviceHAL, descriptor);
            }
            return null;
        }

        /// <summary>
        ///     CANopen master: the HAL (usually a <see cref="CanOpenMaster" />) and, optionally, the node's EDS to read and
        ///     write parameters by name. Init string of Connect: "&lt;adapter hardware ID or index&gt;@&lt;bit rate&gt;",
        ///     e.g. "HW123456@250k".
        /// </summary>
        public static IMaster? CreateCommonMaster(MasterType masterType, ICanOpenMasterHAL deviceHAL,
            DeviceDescriptor.CanOpen.Descriptor? descriptor = null, IValidator? validator = null)
            => CreateCanOpenMaster(masterType, deviceHAL, descriptor, validator);

        public static CanOpen.Device? CreateCanOpenMaster(MasterType masterType, ICanOpenMasterHAL deviceHAL,
            DeviceDescriptor.CanOpen.Descriptor? descriptor = null, IValidator? validator = null) =>
            masterType == MasterType.IxxatCanOpen
                ? new CanOpen.Device("master", validator ?? new CanConnectionValidator(), deviceHAL, descriptor)
                : null;
    }
}
