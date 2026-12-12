"""Check the category metadata in a GitHub REST issue object."""
import argparse
import json
import subprocess
import sys

STATUS_LABELS = {
    "blocked-upstream", "duplicate", "good first issue", "help wanted", "invalid",
    "needs-triage", "wontfix",
}
PLANNING_LABEL_PREFIXES = ("roadmap:", "severity:")


def check_metadata(issue):
    if "pull_request" in issue:
        raise ValueError("Expected an issue number.")
    errors = []
    if not (issue.get("type") or {}).get("name"):
        errors.append("Set an organisation issue type, such as Bug, Feature or Task.")
    labels = {label["name"].casefold() for label in issue.get("labels", [])}
    if not any(not label.startswith(PLANNING_LABEL_PREFIXES) for label in labels - STATUS_LABELS):
        errors.append("Add a relevant category or topic label, such as ci or dependencies.")
    if not (issue.get("milestone") or {}).get("number"):
        errors.append("Assign a release milestone, Maintenance or Unscheduled.")
    return errors


def github_api(endpoint, *arguments):
    """Use the workflow token through gh without invoking a shell."""
    return json.loads(subprocess.check_output(
        ["gh", "api", endpoint, *arguments], text=True
    ))


def assign_unscheduled(repository, number):
    """Default a new issue, preserving assignments made while the job queued."""
    endpoint = f"repos/{repository}/issues/{number}"
    issue = github_api(endpoint)
    if "pull_request" in issue:
        raise ValueError("Expected an issue number.")
    if issue.get("milestone"):
        return
    pages = github_api(f"repos/{repository}/milestones?state=open&per_page=100",
                       "--paginate", "--slurp")
    milestones = [milestone for page in pages for milestone in page
                  if milestone["title"] == "Unscheduled"]
    if len(milestones) != 1:
        raise ValueError("Create an open Unscheduled milestone in this repository.")
    # Look up the repository-local milestone before rechecking the live issue.
    # Later milestone events never call this helper.
    if github_api(endpoint).get("milestone"):
        return
    github_api(endpoint, "--method", "PATCH", "-F", f"milestone={milestones[0]['number']}")
    print("Assigned Unscheduled to the new issue.")


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--assign-unscheduled", action="store_true")
    parser.add_argument("--repository")
    parser.add_argument("--issue", type=int)
    args = parser.parse_args()
    if args.assign_unscheduled:
        if not args.repository or not args.issue or args.issue < 1:
            parser.error("Supply --repository and a positive --issue.")
        assign_unscheduled(args.repository, args.issue)
        return False
    errors = check_metadata(json.load(sys.stdin))
    for error in errors:
        print(f"::error::{error}")
    if errors:
        print("Edit the issue sidebar to complete categorisation. See docs/REPOSITORY-STANDARDS.md.")
    else:
        print("Issue type, category labels and milestone are present.")
    return bool(errors)


if __name__ == "__main__":
    sys.exit(main())
