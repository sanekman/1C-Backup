"""Language checks independent of the Windows desktop and user profile."""
import json
from pathlib import Path
import re
import unittest
from xml.etree import ElementTree

DESKTOP = Path("src/SPBackup.Desktop")
CORE = Path("src/SPBackup.Core")
CYRILLIC = re.compile("[а-яА-ЯёЁ]")
PARAMETER = re.compile(r"\{\d+(?:[^{}]*)\}")


class AgentLanguageTests(unittest.TestCase):
    def labels(self, language):
        tree = ElementTree.parse(DESKTOP / f"UiStrings.{language}.xaml")
        entries = list(tree.getroot())
        labels = {x.attrib["{http://schemas.microsoft.com/winfx/2006/xaml}Key"]: x.text for x in entries}
        self.assertEqual(len(entries), len(labels), "Duplicate translation keys")
        return labels

    def test_english_labels_and_format_arguments(self):
        ru, en = self.labels("ru"), self.labels("en")
        self.assertEqual(ru.keys(), en.keys())
        messages = json.loads((CORE / "AgentText.en.json").read_text(encoding="utf-8"))
        for source, target in [*messages.items(), *((ru[key], en[key]) for key in ru)]:
            self.assertTrue(target and target.strip(), source)
            self.assertNotRegex(target, CYRILLIC)
            self.assertCountEqual(PARAMETER.findall(source), PARAMETER.findall(target), source)

    def test_desktop_labels_use_resources(self):
        labels = self.labels("en")
        for path in sorted(DESKTOP.iterdir()):
            if path.suffix not in (".cs", ".xaml") or "Smoke" in path.name or path.name.startswith("UiStrings."):
                continue
            source = path.read_text(encoding="utf-8")
            for key in re.findall(r'DesktopLanguage.Text\("([^"]+)"\)|DynamicResource (Ui\w+)', source):
                self.assertIn(key[0] or key[1], labels, path.name)
            for line in source.splitlines():
                if line.strip().startswith(("//", "<!--")):
                    continue
                # Language names stay in their own language in the selector.
                self.assertNotRegex(line.replace('Content="Русский" Tag="ru"', ''), CYRILLIC, path.name)

    def test_core_templates_have_english_resources(self):
        messages = json.loads((CORE / "AgentText.en.json").read_text(encoding="utf-8"))
        for path in CORE.glob("*.cs"):
            source = path.read_text(encoding="utf-8")
            for match in re.finditer(r'AgentText\.(?:Get|Format)\((@?)("(?:[^"\\]|\\.)*")', source):
                literal = match[2][1:-1] if match[1] else json.loads(match[2])
                self.assertIn(literal, messages, path.name)
