import importlib.util
from pathlib import Path
import unittest
from unittest.mock import patch

import yaml

spec = importlib.util.spec_from_file_location(
    "issue_metadata", Path(__file__).resolve().parents[1] / "issue_metadata.py"
)
metadata = importlib.util.module_from_spec(spec)
spec.loader.exec_module(metadata)


class IssueMetadataTests(unittest.TestCase):
    def setUp(self):
        self.issue = {
            "type": {"name": "Task"},
            "labels": [{"name": "dependencies"}],
            "milestone": {"number": 42, "title": "Maintenance"},
            "user": {"type": "Bot"},
        }

    def test_accepts_issue_from_automation_and_repository_specific_milestones(self):
        for title in ("Maintenance", "Unscheduled", "2.0.0", "v2.0.0"):
            with self.subTest(title=title):
                self.issue["milestone"]["title"] = title
                self.assertEqual([], metadata.check_metadata(self.issue))

    def test_flags_each_missing_field(self):
        for field, value, message in (
            ("type", None, "issue type"),
            ("labels", [], "category or topic label"),
            ("milestone", None, "milestone"),
        ):
            with self.subTest(field=field, value=value):
                errors = metadata.check_metadata(dict(self.issue, **{field: value}))
                self.assertEqual(1, len(errors))
                self.assertIn(message, errors[0])

    def test_status_and_planning_labels_need_a_topic(self):
        self.issue["labels"] = [
            {"name": name} for name in
            ("blocked-upstream", "Needs-Triage", "help wanted", "roadmap: next", "severity: high")
        ]
        self.assertEqual(1, len(metadata.check_metadata(self.issue)))
        self.issue["labels"].append({"name": "LibreNMS 26.11"})
        self.assertEqual([], metadata.check_metadata(self.issue))

    def test_body_cannot_substitute_for_metadata(self):
        self.assertEqual(3, len(metadata.check_metadata({"body": "Task, ci, v2.0.0"})))

    def test_rejects_pull_request(self):
        with self.assertRaisesRegex(ValueError, "Expected an issue number"):
            metadata.check_metadata(dict(self.issue, pull_request={}))


class DefaultMilestoneTests(unittest.TestCase):
    def test_defaults_missing_milestone_using_repository_local_number(self):
        with patch.object(metadata, "github_api", side_effect=[
            {"milestone": None},
            [[{"title": "2.0.0", "number": 1}], [{"title": "Unscheduled", "number": 23}]],
            {"milestone": None}, {},
        ]) as api:
            metadata.assign_unscheduled("example/project", 7)
        self.assertEqual(api.call_args_list[-1].args,
                         ("repos/example/project/issues/7", "--method", "PATCH", "-F", "milestone=23"))

    def test_preserves_existing_release_and_maintenance_milestones(self):
        for title in ("2.0.0", "Maintenance", "Unscheduled"):
            with self.subTest(title=title), patch.object(metadata, "github_api", return_value={
                "milestone": {"number": 8, "title": title}
            }) as api:
                metadata.assign_unscheduled("example/project", 7)
                api.assert_called_once()

    def test_preserves_assignment_made_during_lookup(self):
        with patch.object(metadata, "github_api", side_effect=[
            {"milestone": None}, [[{"title": "Unscheduled", "number": 23}]],
            {"milestone": {"number": 8}},
        ]) as api:
            metadata.assign_unscheduled("example/project", 7)
        self.assertEqual(api.call_count, 3)
        self.assertFalse(any("PATCH" in call.args for call in api.call_args_list))

    def test_missing_open_unscheduled_fails_without_writing(self):
        with patch.object(metadata, "github_api", side_effect=[{"milestone": None}, [[]]]) as api:
            with self.assertRaisesRegex(ValueError, "Create an open Unscheduled"):
                metadata.assign_unscheduled("example/project", 7)
        self.assertEqual(api.call_count, 2)

    def test_rejects_pull_requests_without_writing(self):
        with patch.object(metadata, "github_api", return_value={"pull_request": {}}) as api:
            with self.assertRaisesRegex(ValueError, "Expected an issue number"):
                metadata.assign_unscheduled("example/project", 7)
        api.assert_called_once()

    def test_only_issues_created_without_a_milestone_can_run_the_write_job(self):
        workflow = yaml.safe_load((Path(__file__).resolve().parents[2] /
                                   ".github/workflows/issue-metadata.yml").read_text())
        job = workflow["jobs"]["default-milestone"]
        # The opened payload is immutable: a later removal must not make an
        # initially scheduled issue eligible for the defaulting job.
        self.assertEqual(job["if"], "github.event_name == 'issues' && "
                         "github.event.action == 'opened' && github.event.issue.milestone == null")
        self.assertEqual(workflow["permissions"]["issues"], "read")
        self.assertEqual(job["permissions"]["issues"], "write")
        validate = workflow["jobs"]["validate"]
        self.assertEqual(validate["needs"], "default-milestone")
        self.assertIn("'skipped'", validate["if"])
        self.assertNotIn("--assign-unscheduled", str(validate))

    def test_forms_allow_submission_without_a_milestone_proposal(self):
        for name in ("bug_report", "feature_request"):
            form = yaml.safe_load((Path(__file__).resolve().parents[2] /
                                   f".github/ISSUE_TEMPLATE/{name}.yml").read_text())
            field = next(item for item in form["body"] if item.get("id") == "milestone")
            self.assertFalse(field.get("validations", {}).get("required", False))
