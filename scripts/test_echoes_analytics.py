import runpy
import unittest
from datetime import date
from pathlib import Path

report = runpy.run_path(str(Path(__file__).with_name("echoes-analytics.py")))


class ReportTests(unittest.TestCase):
    def test_returns_ignore_immature_days_and_visits_from_older_cohorts(self):
        rows = [
            {"observed_day": f"2026-12-{day:02} 00:00:00", "double3": age, "events": count}
            for day, age, count in [(3, 7, 100), (4, 0, 20), (5, 1, 8), (11, 7, 2),
                                    (10, 0, 10), (11, 1, 7), (11, 0, 200)]
        ]
        d1, d7 = report["returns"](rows, date(2026, 12, 12))
        self.assertEqual((d1["eligible_installs"], d1["estimate"]), (30, "50.0%"))
        self.assertEqual((d7["eligible_installs"], d7["estimate"]), (20, "10.0%"))
        self.assertEqual(list(report["returns"]([], date.today()))[1]["estimate"], "Pending")

    def test_queries_are_filtered_weighted_aggregates_without_identifiers(self):
        for query in report["queries"](28, "android", "1.5.12").values():
            self.assertIn("SUM(_sample_interval)", query)
            self.assertIn("blob2 = 'android'", query)
            self.assertIn("blob3 = '1.5.12'", query)
            self.assertNotIn("blob4", query)
            self.assertIn("FROM echoes_gameplay_events", query)


if __name__ == "__main__":
    unittest.main()
