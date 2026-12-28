#!/usr/bin/env python3
"""Summarize the Android roaming log (wifi-events.log) produced by RoamMonitor."""
import argparse
import datetime as dt
import re
import sys
from collections import Counter

LINE = re.compile(r'^(\d{4}-\d{2}-\d{2} \d{2}:\d{2}:\d{2}\.\d{3})\s*\|\s*([A-Z_]+)\s*\|\s*(.*)$')
LOST = re.compile(r'^src=(\S+) net=(\d+) \(prev=(\d+|<none>)\) -> <none>(?:\s|$)')
AVAILABLE = re.compile(r'^src=(\S+) net=(\d+|<none>) -> (\d+)(?:\s|$)')


def parse(path):
    events = []
    with open(path, encoding='utf-8', errors='replace') as f:
        for raw in f:
            m = LINE.match(raw.rstrip('\n'))
            if not m:
                continue
            try:
                ts = dt.datetime.strptime(m.group(1), '%Y-%m-%d %H:%M:%S.%f')
            except ValueError:
                continue  # RoamMonitor uses a zero date if it cannot read local time.
            events.append((ts, m.group(2), m.group(3)))
    return events


def link_drops(events):
    """Pair each source independently. A reconnect may have a new network handle."""
    pending = {}
    drops = []
    for ts, ev, detail in events:
        if ev == 'NET_LOST':
            match = LOST.match(detail)
            if match:
                src, lost, previous = match.groups()
                # A callback for the previous interface can arrive after a handover.
                if lost == previous:
                    pending.setdefault((src, lost), ts)
        elif ev == 'NET_AVAILABLE':
            match = AVAILABLE.match(detail)
            if not match:
                continue
            src, previous, current = match.groups()
            same_source = [key for key in pending if key[0] == src]
            key = (src, current)
            if key not in pending:
                if previous != '<none>' or len(same_source) != 1:
                    continue
                key = same_source[0]
            start = pending.pop(key)
            if ts >= start:
                drops.append((start, (ts - start).total_seconds(), src, key[1], current))
    return sorted(drops)


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument('log')
    args = ap.parse_args()
    events = parse(args.log)
    if not events:
        print('no parsable events')
        return 1
    span = (events[-1][0] - events[0][0]).total_seconds()
    print(f'events={len(events)} span={span/3600:.2f}h')
    print('counts:', dict(Counter(e for _, e, _ in events).most_common()))
    roams = []
    ip_changes = []
    drops = link_drops(events)
    for ts, ev, detail in events:
        if ev == 'BSSID_CHANGE':
            # Ignore baseline/placeholders so the roam count reflects real AP changes.
            m2 = re.match(r'bssid=(\S+) -> (\S+)', detail)
            if not m2 or m2.group(1) == '<none>' or m2.group(1).startswith('02:00') or m2.group(2).startswith('02:00'):
                continue
            roams.append((ts, detail))
        elif ev == 'IP_CHANGE':
            ip_changes.append((ts, detail))
    print(f'BSSID changes={len(roams)} IP changes={len(ip_changes)} link drops={len(drops)}')
    if roams:
        print('\n-- BSSID changes (latest 20) --')
        last = None
        for ts, detail in roams[-20:]:
            gap = '' if last is None else f' (+{(ts-last).total_seconds():.0f}s)'
            last = ts
            print(f'{ts:%H:%M:%S}{gap} {detail[:180]}')
    if ip_changes:
        print('\n-- IP changes --')
        for ts, detail in ip_changes[-20:]:
            print(f'{ts:%H:%M:%S} {detail[:180]}')
    if drops:
        print('\n-- link drops (latest 20) --')
        for ts, seconds, src, old, new in drops[-20:]:
            print(f'{ts:%H:%M:%S} down {seconds:.0f}s src={src} net={old} -> {new}')
    auth = [e for e in events if e[1] == 'AUTH']
    if auth:
        print('\n-- AUTH events (latest 30) --')
        for ts, _, detail in auth[-30:]:
            print(f'{ts:%H:%M:%S} {detail[:200]}')
    return 0


if __name__ == '__main__':
    sys.exit(main())
