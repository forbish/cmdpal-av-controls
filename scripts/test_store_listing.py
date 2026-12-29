import json
import runpy
import unittest
from pathlib import Path
from unittest.mock import patch

listing = runpy.run_path(str(Path(__file__).with_name("store-listing.py")))


class StoreListingTests(unittest.TestCase):
    def test_shared_gallery_copy(self):
        source = listing["read_source"]()
        gallery = listing["gallery_fields"]()
        store = listing["listing_fields"]()
        self.assertEqual(set(store), {"listings"})
        for key in ("title", "description", "shortDescription"):
            self.assertEqual(gallery[key], store["listings"]["en-us"]["baseListing"][key])
        self.assertEqual(gallery["installSources"], [{"type": "msstore", "id": source["productId"]}])
        self.assertNotIn("releaseNotes", gallery)

    def test_gallery_summary_limit(self):
        source = listing["read_source"]()
        source["listings"]["en-us"]["baseListing"]["shortDescription"] = "a" * 201
        with patch("json.loads", return_value=source), self.assertRaisesRegex(ValueError, "Gallery shortDescription"):
            listing["gallery_fields"]()

    def test_invalid_feature_list(self):
        source = json.loads((listing["ROOT"] / "store/listing.json").read_text(encoding="utf-8"))
        for invalid in ("one long string", {"feature": "value"}, [None], [" "], ["x" * 201], ["x" * 200 + " "], ["x"] * 21):
            source["listings"]["en-us"]["baseListing"]["features"] = invalid
            with self.subTest(features=invalid), patch("json.loads", return_value=source), self.assertRaises(ValueError):
                listing["listing_fields"]()

    def test_description_limit_includes_exported_whitespace(self):
        source = json.loads((listing["ROOT"] / "store/listing.json").read_text(encoding="utf-8"))
        source["listings"]["en-us"]["baseListing"]["description"] = "x" * 10000 + " "
        with patch("json.loads", return_value=source), self.assertRaisesRegex(ValueError, "description"):
            listing["listing_fields"]()

    def test_invalid_screenshots(self):
        art = json.loads((listing["ROOT"] / "store/listing.json").read_text(encoding="utf-8"))["artwork"]
        for shots in ([], ["assets/dock-controls.png"], ["assets/speaker-flyout.png"] * 2,
                      ["assets/social-preview.png"], ["assets/flyout/mute-pressed.svg"], ["missing.png"] * 11):
            with self.subTest(shots=shots), self.assertRaises(ValueError):
                listing["check_artwork"]({**art, "screenshots": shots})

    def test_poster_requires_portrait_dimensions(self):
        art = listing["read_source"]()["artwork"]
        with self.assertRaisesRegex(ValueError, "Invalid Store dimensions"):
            listing["check_artwork"]({**art, "posterArt": "assets/speaker-flyout.png"})

    def test_customer_notes(self):
        body = """### What's Changed
* Use **separate** [devices](https://example.com) by @developer in https://github.com/example/app/pull/3
- Adjust volume (#5)
<!-- internal -->
### New Contributors
* @developer made their first contribution
**Full Changelog**: https://example.com
"""
        self.assertEqual(listing["store_notes"](body), "- Use separate devices\n- Adjust volume")

    def test_unhandled_reference(self):
        with self.assertRaises(ValueError):
            listing["store_notes"]("- See https://github.com/example/app/issues/3")


if __name__ == "__main__":
    unittest.main()
