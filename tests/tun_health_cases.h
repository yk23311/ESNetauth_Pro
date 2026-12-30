/* Synthetic IP Helper rows only. Never call the real Windows sampler. */
static void test_tun_health_cases(void)
{
    MIB_IF_ROW2 adapters[3] = {0};
    MIB_IPINTERFACE_ROW ipv4[3] = {0};
    MIB_UNICASTIPADDRESS_ROW addresses[3] = {0};
    MIB_IPFORWARD_ROW2 routes[3] = {0};
    uint64_t stamp, original;
    for (ULONG i = 0; i < 3; ++i) {
        NET_LUID id = {0};
        id.Value = 100 + i;
        adapters[i].InterfaceLuid = ipv4[i].InterfaceLuid =
            addresses[i].InterfaceLuid = routes[i].InterfaceLuid = id;
        adapters[i].OperStatus = IfOperStatusUp;
        ipv4[i].Family = addresses[i].Address.si_family = AF_INET;
        ipv4[i].Connected = TRUE;
        addresses[i].DadState = IpDadStatePreferred;
        addresses[i].ValidLifetime = routes[i].ValidLifetime = 3600;
        addresses[i].Address.Ipv4.sin_addr.s_addr = htonl(0xc0000201u + i);
        routes[i].DestinationPrefix.Prefix.si_family = routes[i].NextHop.si_family = AF_INET;
        routes[i].NextHop.Ipv4.sin_addr.s_addr = htonl(0xc00002feu);
    }
    adapters[0].InterfaceAndOperStatusFlags.HardwareInterface = TRUE;
    ipv4[0].Metric = 25;
    wcscpy(adapters[1].Alias, L"ESNetauth-TUN");
    /* Raw GUID bytes from sing-tun, before Windows field byte ordering. */
    static const unsigned char guid[] = { 0x01, 0x07, 0x67, 0x59, 0x7a, 0x35, 0xe8, 0xc2,
        0x84, 0x11, 0x02, 0x6d, 0xd7, 0x69, 0xf7, 0x4e };
    memcpy(&adapters[1].InterfaceGuid, guid, sizeof guid);
    addresses[1].Address.Ipv4.sin_addr.s_addr = htonl(0xc6120001u);
    addresses[1].OnLinkPrefixLength = 30;
    addresses[1].CreationTimeStamp.QuadPart = 123456789;
    routes[1].NextHop.Ipv4.sin_addr.s_addr = htonl(0xc6120002u);
    ULONG count = 2;
#define SAMPLE_TUN() na_tun_evaluate(adapters, count, ipv4, count, addresses, count, routes, count, &stamp)
    CHECK(SAMPLE_TUN() == NA_TUN_OK && stamp);
    original = stamp;
    ++routes[1].Age;
    CHECK(SAMPLE_TUN() == NA_TUN_OK && stamp == original);
    ++addresses[1].CreationTimeStamp.QuadPart;
    CHECK(SAMPLE_TUN() == NA_TUN_OK && stamp != original);
    count = 1;
    CHECK(SAMPLE_TUN() == NA_TUN_MISSING && !stamp);
    count = 2;
    adapters[1].OperStatus = IfOperStatusDown;
    CHECK(SAMPLE_TUN() == NA_TUN_MISSING);
    adapters[0].OperStatus = IfOperStatusDown;
    CHECK(SAMPLE_TUN() == NA_TUN_OFFLINE);
    adapters[0].OperStatus = adapters[1].OperStatus = IfOperStatusUp;
    routes[0].ValidLifetime = 0;
    CHECK(SAMPLE_TUN() == NA_TUN_OFFLINE);
    routes[0].ValidLifetime = 3600;
    ipv4[1].DisableDefaultRoutes = TRUE;
    CHECK(SAMPLE_TUN() == NA_TUN_UNKNOWN);
    ipv4[1].DisableDefaultRoutes = FALSE;
    addresses[1].DadState = IpDadStateDuplicate;
    CHECK(SAMPLE_TUN() == NA_TUN_UNKNOWN);
    addresses[1].DadState = IpDadStateInvalid;
    CHECK(SAMPLE_TUN() == NA_TUN_MISSING);
    addresses[1].DadState = IpDadStatePreferred;
    addresses[1].OnLinkPrefixLength = 24;
    CHECK(SAMPLE_TUN() == NA_TUN_MISSING);
    addresses[1].OnLinkPrefixLength = 30;
    routes[1].DestinationPrefix.PrefixLength = 30;
    CHECK(SAMPLE_TUN() == NA_TUN_MISSING);
    routes[1].DestinationPrefix.PrefixLength = 0;
    routes[1].NextHop.Ipv4.sin_addr.s_addr = htonl(0xc00002feu);
    CHECK(SAMPLE_TUN() == NA_TUN_UNKNOWN);
    routes[1].NextHop.Ipv4.sin_addr.s_addr = htonl(0xc6120002u);
    routes[1].Metric = 5;
    ipv4[1].Metric = 21;
    CHECK(SAMPLE_TUN() == NA_TUN_MISSING);
    ipv4[1].Metric = 20;
    CHECK(SAMPLE_TUN() == NA_TUN_UNKNOWN);
    ipv4[1].Metric = 0;
    adapters[1].InterfaceGuid.Data1 ^= 1;
    CHECK(SAMPLE_TUN() == NA_TUN_UNKNOWN);
    adapters[1].InterfaceGuid.Data1 ^= 1;
    adapters[1].InterfaceAndOperStatusFlags.HardwareInterface = TRUE;
    CHECK(SAMPLE_TUN() == NA_TUN_UNKNOWN);
    adapters[1].InterfaceAndOperStatusFlags.HardwareInterface = FALSE;
    count = 3;
    CHECK(SAMPLE_TUN() == NA_TUN_UNKNOWN);
    routes[2].InterfaceLuid.Value = 999;
    CHECK(SAMPLE_TUN() == NA_TUN_UNKNOWN);
    routes[2].InterfaceLuid = adapters[2].InterfaceLuid;
    routes[2].Metric = 50;
    CHECK(SAMPLE_TUN() == NA_TUN_OK);
    routes[2].DestinationPrefix.PrefixLength = 1;
    CHECK(SAMPLE_TUN() == NA_TUN_UNKNOWN);
    routes[2].DestinationPrefix.PrefixLength = 24;
    CHECK(SAMPLE_TUN() == NA_TUN_OK);
    addresses[2].Address = addresses[1].Address;
    CHECK(SAMPLE_TUN() == NA_TUN_UNKNOWN);
#undef SAMPLE_TUN
}
