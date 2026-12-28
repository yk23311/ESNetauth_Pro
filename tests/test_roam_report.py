"""Local simulated event sequences for the Android roaming report."""
import datetime as dt
import sys
import tempfile
import unittest
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parents[1] / "tools"))
from roam_report import link_drops, parse


def event(second, kind, detail):
    return dt.datetime(2026, 1, 1, 0, 0, second), kind, detail


class RoamingTests(unittest.TestCase):
    def test_interleaved_sources_and_new_handle(self):
        events = [
            event(1, "NET_LOST", "src=wifi net=11 (prev=11) -> <none> if=wlan0"),
            event(2, "NET_LOST", "src=default net=11 (prev=11) -> <none> if=wlan0"),
            event(3, "NET_AVAILABLE", "src=default net=<none> -> 22 if=rmnet0"),
            event(7, "NET_AVAILABLE", "src=wifi net=<none> -> 33 if=wlan0"),
        ]
        self.assertEqual(link_drops(events), [
            (events[0][0], 6, "wifi", "11", "33"),
            (events[1][0], 1, "default", "11", "22"),
        ])

    def test_late_loss_and_duplicate(self):
        events = [
            event(1, "NET_LOST", "src=wifi net=11 (prev=22) -> <none>"),
            event(2, "NET_LOST", "src=wifi net=22 (prev=22) -> <none>"),
            event(3, "NET_LOST", "src=wifi net=22 (prev=<none>) -> <none>"),
            event(6, "NET_AVAILABLE", "src=wifi net=<none> -> 22"),
        ]
        self.assertEqual(link_drops(events), [(events[1][0], 4, "wifi", "22", "22")])

    def test_do_not_pair_another_source_or_concurrent_network(self):
        self.assertEqual(link_drops([
            event(1, "NET_LOST", "src=wifi net=11 (prev=11) -> <none>"),
            event(2, "NET_AVAILABLE", "src=default net=<none> -> 22"),
            event(3, "NET_AVAILABLE", "src=wifi net=44 -> 55"),
        ]), [])

    def test_overlapping_networks_match_exact_identity_first(self):
        events = [
            event(1, "NET_LOST", "src=wifi net=11 (prev=11) -> <none>"),
            event(2, "NET_LOST", "src=wifi net=22 (prev=22) -> <none>"),
            event(3, "NET_AVAILABLE", "src=wifi net=<none> -> 33"),
            event(4, "NET_AVAILABLE", "src=wifi net=<none> -> 11"),
            event(7, "NET_AVAILABLE", "src=wifi net=<none> -> 22"),
        ]
        self.assertEqual(link_drops(events), [
            (events[0][0], 3, "wifi", "11", "11"),
            (events[1][0], 5, "wifi", "22", "22"),
        ])

    def test_skip_zero_timestamp(self):
        with tempfile.TemporaryDirectory() as directory:
            logfile = Path(directory) / "synthetic.log"
            logfile.write_text("0000-00-00 00:00:00.000 | AUTH | invalid clock\n"
                               "2026-01-01 00:00:02.000 | AUTH | done\n", encoding="utf-8")
            self.assertEqual(parse(logfile), [event(2, "AUTH", "done")])


if __name__ == "__main__":
    unittest.main()
