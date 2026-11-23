#!/usr/bin/env python3
"""Unit tests for sim_env (boolean switches and the agent key the simulated devices present)."""

import os
import sys
import unittest
from unittest import mock

sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))

import sim_env  # noqa: E402


class EnvFlagTests(unittest.TestCase):
    def flag(self, value, default):
        env = {} if value is None else {"SIM_TEST_FLAG": value}
        with mock.patch.dict(os.environ, env, clear=True):
            return sim_env.env_flag("SIM_TEST_FLAG", default)

    def test_true_and_false_spellings_in_any_case(self):
        for value in ("1", "true", "TRUE", "Yes", " on "):
            self.assertTrue(self.flag(value, False), value)
        for value in ("0", "false", "False", "NO", "off"):
            self.assertFalse(self.flag(value, True), value)

    def test_unset_empty_or_unknown_is_the_default(self):
        for value in (None, "", "maybe"):
            self.assertTrue(self.flag(value, True), value)
            self.assertFalse(self.flag(value, False), value)


class AgentKeyTests(unittest.TestCase):
    def test_explicit_then_environment_then_dev_key(self):
        with mock.patch.dict(os.environ, {"HEIMDALL_AGENT_KEY": "from-env"}, clear=True):
            self.assertEqual(sim_env.agent_key("explicit"), "explicit")
            self.assertEqual(sim_env.agent_key(""), "")
            self.assertEqual(sim_env.agent_key(), "from-env")
        with mock.patch.dict(os.environ, {}, clear=True):
            self.assertEqual(sim_env.agent_key(), sim_env.DEFAULT_AGENT_KEY)


if __name__ == "__main__":
    unittest.main()
