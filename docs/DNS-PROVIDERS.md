# AppTun v0.2 DNS provider catalog

The built-in catalog is limited to classic UDP/53 resolver endpoints. It does not enable
TCP DNS, DNS-over-HTTPS, DNS-over-TLS, or DNS-over-QUIC.

Addresses were verified on 2026-07-15 against provider-owned documentation:

| Provider | IPv4 | IPv6 | Official source |
|---|---|---|---|
| Google Public DNS | `8.8.8.8`, `8.8.4.4` | `2001:4860:4860::8888`, `2001:4860:4860::8844` | https://developers.google.com/speed/public-dns/docs/using |
| Cloudflare | `1.1.1.1`, `1.0.0.1` | `2606:4700:4700::1111`, `2606:4700:4700::1001` | https://developers.cloudflare.com/1.1.1.1/setup/windows/ |
| AliDNS | `223.5.5.5`, `223.6.6.6` | `2400:3200::1`, `2400:3200:baba::1` | https://help.aliyun.com/en/dns/httpdns-ios14-native-encryption-dns-scheme and https://help.aliyun.com/en/dns/pvtz-intelligent-analysis-of-vpc-single-line-egress-based-on-forwarding-management |
| Tencent DNSPod | `119.29.29.29` | Not included because the reviewed official page did not publish one | https://docs.dnspod.cn/dns/check-effective/ |

Named providers are compiled into AppTun. Custom accepts IP literals only. If a provider
has no address matching the intercepted UDP socket family, the DNS datagram is blocked
rather than silently falling back to System DNS.

Return to the [documentation center](README.md), [architecture](ARCHITECTURE.md), or
[project agent guide](../AGENT.md).
