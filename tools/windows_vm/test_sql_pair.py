"""Preflight for the host/guest outage handshake. No Windows installation required."""
import json
import unittest
from unittest.mock import Mock, patch

import sql_pair


class OutageControllerTests(unittest.TestCase):
    def setUp(self):
        self.agent = Mock()
        self.sql = Mock()
        self.result = dict(phase='agent', success=True, baseline='a', failed='b', run='c',
                           firstHash='1' * 64, sha256='2' * 64)
        self.report = {}

    def exercise(self, states=('Stopped', 'Running'), early=False):
        # For each transition: no final report yet, request exists, acknowledge.
        self.agent.side_effect = [''] + ([] if early else ['', 'True', ''] * 2) + [json.dumps(self.result)]
        self.sql.side_effect = [
            '', json.dumps(dict(phase='offline', success=True, sqlState=states[0])),
            '', json.dumps(dict(phase='online', success=True, sqlState=states[1]))]
        with patch.object(sql_pair.time, 'sleep'), patch('builtins.print'):
            sql_pair.exercise_outage(self.sql, self.agent, self.report)

    def test_confirmed_transitions_in_order(self):
        self.exercise()
        self.assertEqual(list(self.report), ['offline', 'online', 'agent'])
        commands = [call.args[0] for call in self.agent.call_args_list]
        for i, phase in [(2, 'offline'), (5, 'online')]:
            self.assertIn(rf'C:\SPBLab\results\{phase}.request', commands[i])
            self.assertIn(rf'C:\SPBLab\results\{phase}.ready', commands[i + 1])

    def test_no_acknowledgement_if_sql_did_not_stop(self):
        with self.assertRaisesRegex(RuntimeError, 'offline'):
            self.exercise(states=('Running', 'Running'))
        self.assertFalse(any('.ready' in call.args[0] for call in self.agent.call_args_list))

    def test_no_acknowledgement_if_sql_did_not_restart(self):
        with self.assertRaisesRegex(RuntimeError, 'online'):
            self.exercise(states=('Stopped', 'Stopped'))
        self.assertFalse(any('online.ready' in call.args[0] for call in self.agent.call_args_list))

    def test_no_success_without_outage(self):
        with self.assertRaisesRegex(RuntimeError, 'Missing independent'):
            self.exercise(early=True)

    def test_no_success_with_replayed_run(self):
        self.result['run'] = self.result['baseline']
        with self.assertRaisesRegex(RuntimeError, 'Missing independent'):
            self.exercise()

    def test_no_success_with_old_backup(self):
        self.result['sha256'] = self.result['firstHash']
        with self.assertRaisesRegex(RuntimeError, 'Missing independent'):
            self.exercise()
