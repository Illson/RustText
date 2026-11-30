import unittest

from run import passed_readiness


class ReadinessGateTests(unittest.TestCase):
    def test_requires_acknowledgement_clean_exit_and_unchanged_source(self):
        successful = {
            "status": "raster-confirmed",
            "probeRestored": True,
            "sourceUnchanged": True,
            "normalClose": True,
            "desktopClosed": True,
            "exitCode": 0,
        }
        self.assertTrue(passed_readiness(successful))

        for field, rejected in (
            ("status", "readiness-failed"),
            ("probeRestored", False),
            ("sourceUnchanged", False),
            ("normalClose", False),
            ("desktopClosed", False),
            ("exitCode", 7),
            ("exitCode", None),
        ):
            with self.subTest(field=field, value=rejected):
                self.assertFalse(passed_readiness(successful | {field: rejected}))
