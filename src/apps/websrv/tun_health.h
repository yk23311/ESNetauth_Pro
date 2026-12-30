#ifndef NA_TUN_HEALTH_H
#define NA_TUN_HEALTH_H

/* IPv4 snapshot only. No sockets, route mutations, NLA requests or driver calls.
 * Include after winsock2, ws2tcpip and iphlpapi. */
#include <stdint.h>
#include <stdbool.h>
#include <string.h>

enum na_tun_health { NA_TUN_UNKNOWN, NA_TUN_OFFLINE, NA_TUN_MISSING, NA_TUN_OK };

/* sing-tun v0.4.30 generateGUIDByDeviceName("ESNetauth-TUN"), in Windows
 * byte order. Do not try to repair another virtual adapter with our alias. */
static const GUID na_tun_guid = { 0x59670701, 0x357a, 0xc2e8,
    {0x84, 0x11, 0x02, 0x6d, 0xd7, 0x69, 0xf7, 0x4e} };

static enum na_tun_health na_tun_evaluate(
    const MIB_IF_ROW2 *adapters, ULONG n_adapters,
    const MIB_IPINTERFACE_ROW *ipv4, ULONG n_ipv4,
    const MIB_UNICASTIPADDRESS_ROW *addresses, ULONG n_addresses,
    const MIB_IPFORWARD_ROW2 *routes, ULONG n_routes, uint64_t *stamp)
{
    /* Our fake-ip-range is 198.18.0.1/16. Mihomo narrows it to /30 and
     * sing-tun installs 0/0 via the next address on Windows. */
    const ULONG local = htonl(0xc6120001u), gateway = htonl(0xc6120002u);
    uint64_t physical = UINT64_MAX, other = UINT64_MAX, capture = UINT64_MAX;
    uint64_t generation = 0;
    *stamp = 0;
    /* IP Helper tables are not read atomically. If a default route belongs
     * to an interface created mid-sample, wait for a consistent snapshot. */
    for (ULONG i = 0; i < n_routes; ++i) {
        const MIB_IPFORWARD_ROW2 *r = &routes[i];
        if (r->DestinationPrefix.Prefix.si_family != AF_INET || r->DestinationPrefix.PrefixLength > 1 ||
            !r->ValidLifetime || r->Loopback) continue;
        ULONG j = 0;
        while (j < n_adapters && adapters[j].InterfaceLuid.Value != r->InterfaceLuid.Value) ++j;
        if (j == n_adapters) return NA_TUN_UNKNOWN;
    }
    for (ULONG i = 0; i < n_adapters; ++i) {
        const MIB_IF_ROW2 *adapter = &adapters[i];
        bool hardware = adapter->InterfaceAndOperStatusFlags.HardwareInterface;
        bool named = _wcsicmp(adapter->Alias, L"ESNetauth-TUN") == 0;
        bool owned = !memcmp(&adapter->InterfaceGuid, &na_tun_guid, sizeof(GUID));
        if (named != owned || (owned && hardware)) return NA_TUN_UNKNOWN;
        if (adapter->OperStatus != IfOperStatusUp) continue;
        uint64_t luid = adapter->InterfaceLuid.Value;
        const MIB_IPINTERFACE_ROW *ip = NULL;
        for (ULONG j = 0; j < n_ipv4; ++j) {
            if (ipv4[j].InterfaceLuid.Value == luid && ipv4[j].Family == AF_INET) {
                ip = &ipv4[j];
                break;
            }
        }
        /* sing-tun never clears an interface policy disabling defaults.
         * Restarting would not fix it and could conflict with another VPN. */
        if (owned && ip && ip->DisableDefaultRoutes) return NA_TUN_UNKNOWN;
        if (!ip || !ip->Connected) continue;
        bool usable = false;
        for (ULONG j = 0; j < n_addresses; ++j) {
            const MIB_UNICASTIPADDRESS_ROW *a = &addresses[j];
            if (a->InterfaceLuid.Value != luid || a->Address.si_family != AF_INET) continue;
            ULONG addr = a->Address.Ipv4.sin_addr.s_addr;
            if (addr == local && a->DadState == IpDadStateDuplicate) return NA_TUN_UNKNOWN;
            if (!a->ValidLifetime || a->DadState != IpDadStatePreferred || a->SkipAsSource) continue;
            if (owned) {
                if (addr != local || a->OnLinkPrefixLength != 30) continue;
                /* LUID can survive an NDIS rebind. Address creation time
                 * changes on recreation, unlike route age on every poll. */
                generation = luid ^ (uint64_t)a->CreationTimeStamp.QuadPart;
            } else {
                if (addr == local) return NA_TUN_UNKNOWN;
                if (!addr || (ntohl(addr) >> 16) == 0xa9feu) continue;
            }
            usable = true;
        }
        if (!usable) continue;
        for (ULONG j = 0; j < n_routes; ++j) {
            const MIB_IPFORWARD_ROW2 *r = &routes[j];
            if (r->InterfaceLuid.Value != luid || r->DestinationPrefix.Prefix.si_family != AF_INET ||
                !r->ValidLifetime || r->Loopback) continue;
            /* A VPN's split defaults outrank 0/0 regardless of metric. */
            if (!owned && r->DestinationPrefix.PrefixLength == 1) return NA_TUN_UNKNOWN;
            if (r->DestinationPrefix.PrefixLength || ip->DisableDefaultRoutes) continue;
            uint64_t cost = (uint64_t)ip->Metric + r->Metric;
            if (owned) {
                if (r->NextHop.si_family != AF_INET || r->NextHop.Ipv4.sin_addr.s_addr != gateway)
                    return NA_TUN_UNKNOWN;
                if (cost < capture) capture = cost;
            } else if (hardware) {
                if (cost < physical) physical = cost;
            } else if (cost < other) other = cost;
        }
    }
    if (physical == UINT64_MAX) return NA_TUN_OFFLINE;
    if (physical == capture || (other != UINT64_MAX && other <= capture)) return NA_TUN_UNKNOWN;
    if (capture > physical) return NA_TUN_MISSING;
    *stamp = generation;
    return NA_TUN_OK;
}

#ifdef NA_TUN_PROBE_FAKE
static enum na_tun_health na_tun_probe(uint64_t *stamp);
#else
static enum na_tun_health na_tun_probe(uint64_t *stamp)
{
    MIB_IF_TABLE2 *adapters = NULL;
    MIB_IPINTERFACE_TABLE *ipv4 = NULL;
    MIB_UNICASTIPADDRESS_TABLE *addresses = NULL;
    MIB_IPFORWARD_TABLE2 *routes = NULL;
    enum na_tun_health result = NA_TUN_UNKNOWN;
    *stamp = 0;
    if (GetIfTable2(&adapters) == NO_ERROR && GetIpInterfaceTable(AF_INET, &ipv4) == NO_ERROR &&
        GetUnicastIpAddressTable(AF_INET, &addresses) == NO_ERROR &&
        GetIpForwardTable2(AF_INET, &routes) == NO_ERROR) {
        result = na_tun_evaluate(adapters->Table, adapters->NumEntries, ipv4->Table, ipv4->NumEntries,
                                 addresses->Table, addresses->NumEntries, routes->Table, routes->NumEntries, stamp);
    }
    if (routes) FreeMibTable(routes);
    if (addresses) FreeMibTable(addresses);
    if (ipv4) FreeMibTable(ipv4);
    if (adapters) FreeMibTable(adapters);
    return result;
}
#endif
#endif
