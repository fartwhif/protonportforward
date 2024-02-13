using Mono.Nat;

using SharpNetSH;

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Threading;

namespace protonportforward
{
    internal class Program
    {
        private static string interfaceAddress = "";
        private static string gatewayAddress = "";
        private static string norule = "No rules match the specified criteria.";//exitcode 1 normalexit false responseobject null
        private static string ruleNamePrefix = "protonportforward";
        private static List<INatDevice> devices = new List<INatDevice>();
        private static Dictionary<string, Thread> relays = new Dictionary<string, Thread>();//for UDP
        private static List<Mapping> desiredMappings = new List<Mapping>() { };
        private static List<string> configured = new List<string> { };

        class MyMapping
        {
            public Mapping mapping { get; set; }
            public bool Proxy { get; set; }
        }



        static void Main(string[] args)
        {
            Random rand = new Random();

            //protonvpn does not respect requested public port anyway, so might as well maek them both random
            //the app will be telling the internet about its configured port,
            //so it needs to be reconfigured after this tool launches with the ports that are given

            //i hear there are max of 5, tested and it maxed out at 9 "Error OutOfResources: Could not modify the port map"

            //server actually couples the public port tcp and udp as long as you request the same port number (or is it the same private port, or both, not sure)

            //apps that only expect to receive but won't allow configure then change priv port to its hardcoded port and comment out the calls to configure and udp proxy and all you get is the proton forward
            var port = 0;
            port = rand.Next(1025, 65534);
            desiredMappings.Add(new Mapping(Protocol.Tcp, 27364, 27364));
            desiredMappings.Add(new Mapping(Protocol.Udp, 27364, 27364));
            port = rand.Next(1025, 65534);
            desiredMappings.Add(new Mapping(Protocol.Tcp, 49507, 49507));
            desiredMappings.Add(new Mapping(Protocol.Udp, 49507, 49507));
            port = rand.Next(1025, 65534);
            desiredMappings.Add(new Mapping(Protocol.Tcp, 22803, 22803));
            desiredMappings.Add(new Mapping(Protocol.Udp, 22803, 22803));

            var netsh = new NetSH(new CommandLineHarness());
            IResponse resp;
            resp = netsh.AdvFirewall.Firewall.Delete.Rule($"{ruleNamePrefix}1Tcp");
            resp = netsh.AdvFirewall.Firewall.Delete.Rule($"{ruleNamePrefix}2Udp");
            resp = netsh.AdvFirewall.Firewall.Delete.Rule($"{ruleNamePrefix}3Tcp");
            resp = netsh.AdvFirewall.Firewall.Delete.Rule($"{ruleNamePrefix}4Udp");
            resp = netsh.AdvFirewall.Firewall.Delete.Rule($"{ruleNamePrefix}5Tcp");
            resp = netsh.AdvFirewall.Firewall.Delete.Rule($"{ruleNamePrefix}6Udp");

            GetAddresses();
            NatUtility.DeviceFound += NatUtility_DeviceFound;
            NatUtility.Search(IPAddress.Parse(gatewayAddress), NatProtocol.Pmp);

            int i = 0;
            Stopwatch sw = Stopwatch.StartNew();

            bool first = true;
            while (true)
            {
                if (sw.Elapsed > TimeSpan.FromSeconds(30))//proton granted nat-pmp port forwards last only 1 minute (not yet confirmed but it responds as if they expire in 60s)
                {
                    foreach (var dev in devices)//should just be the 1
                    {
                        i = 0;
                        foreach (var desiredMapping in desiredMappings)
                        {
                            i++;
                            var confName = $"{ruleNamePrefix}{i}{desiredMapping.Protocol}";
                            var granted = dev.CreatePortMap(desiredMapping);
                            Console.WriteLine(granted.ToString());
                            Configure(confName, desiredMapping, granted, netsh);

                            if (granted.PublicPort != desiredMapping.PublicPort)//probably don't need this conditional, always true
                            {

                                switch (granted.Protocol)
                                {
                                    case Protocol.Tcp:
                                        //we already set up our windows forward
                                        break;
                                    case Protocol.Udp:
                                        RelayConfig relayConfig = new RelayConfig(granted.Protocol, granted.PrivatePort, interfaceAddress, granted.PublicPort, interfaceAddress);
                                        if (!relays.ContainsKey(relayConfig.GetHash()))
                                        {
                                            Thread t = new Thread((_) =>
                                            {
                                                var ru = new RelayUDP(relayConfig);
                                                ru.Run();
                                            });
                                            t.Start();
                                            relays.Add(relayConfig.GetHash(), t);
                                        }
                                        break;
                                }
                            }
                        }
                    }
                    sw.Restart();
                }
                Thread.Sleep(100);
            }
        }

        private static void Configure(string confName, Mapping desiredMapping, Mapping granted, NetSH netsh)
        {
            if (configured.Contains(confName))
                return;

            IResponse resp = null;
            SharpNetSH.ADVFIREWALL.FIREWALL.Enums.Protocol prot = (desiredMapping.Protocol == Mono.Nat.Protocol.Udp) ?
                SharpNetSH.ADVFIREWALL.FIREWALL.Enums.Protocol.Udp : SharpNetSH.ADVFIREWALL.FIREWALL.Enums.Protocol.Tcp;
            var act = SharpNetSH.ADVFIREWALL.FIREWALL.Enums.Action.Allow;
            var dir = SharpNetSH.ADVFIREWALL.FIREWALL.Enums.Direction.In;

            resp = netsh.AdvFirewall.Firewall.Add.Rule(confName, dir, act, protocol: prot, localport: granted.PrivatePort);//add the firewall rule

            if (desiredMapping.Protocol == Protocol.Tcp)
            {
                var addr = IPAddress.Parse(interfaceAddress);
                //most apps require private and public port to be the same, but proton service doesn't allow a specific public port
                //so force them the same and then reconfigure the app to use the issued, random public port
                //ideally the app does nat-pmp itself and handles this unusual facet gracefully, such as qBittorent
                //less ideally the app would allow you to tell it 2 ports via RPC or something, one for private and one for public
                //if any of the forwarded ports can't be configured in the app then proxies probably won't work
                resp = netsh.Interface.PortProxy.Add.v4tov4(addr, granted.PrivatePort, addr, granted.PublicPort); //add the port forwarding
            }
            configured.Add(confName);

        }

        private static void NatUtility_DeviceFound(object sender, DeviceEventArgs e)
        {
            Console.WriteLine(e.Device.ToString());
            devices.Add(e.Device);
        }
        private static void GetAddresses()
        {
            var k = NetworkInterface.GetAllNetworkInterfaces();

            var y = NetworkInterface
               .GetAllNetworkInterfaces()
               .Where(n => n.OperationalStatus == OperationalStatus.Up)
               .Where(n => n.NetworkInterfaceType != NetworkInterfaceType.Loopback)
               .Where(a => ((int)a.NetworkInterfaceType == 53) || a.Name.ToUpper().Contains("OPENVPN") || a.Name.ToUpper().Contains("PROTON"));

            if (y.Count() != 1)
            {
                throw new Exception($"Found either zero or more than one potential network interfaces when searching for ProtonVPN/OpenVPN interface.  Aborting.");
            }

            var _interface = y.First();
            var ipProps = _interface.GetIPProperties();
            interfaceAddress = ipProps.UnicastAddresses.First(b => b.Address.AddressFamily == AddressFamily.InterNetwork).Address.ToString();
            //dns server is the "gateway" that takes nat-pmp requests
            //another strange facet of proton that i think most apps attempting nat-pmp do not expect
            gatewayAddress = ipProps.DnsAddresses.First(b => b.AddressFamily == AddressFamily.InterNetwork).ToString();
        }
    }
}
