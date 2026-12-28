# shellcheck shell=bash
# Sourced by build-project.sh in the build copy (/work/src), before restore and build, when the
# repository's sources.json entry sets prepare to "git-snapshot".
#
# Some build tools read version information from git and fail without a repository. TurnerSoftware
# .BuildVersioning, for example, needs a .git folder. The build copy leaves .git out, so this creates a
# repository with one commit of the copy. The commit only feeds version metadata; compiled code does not
# depend on it. The submodule's own .git is never touched.

# The copy keeps the checkout's file owner, which on a Linux host is not the container's user, and git
# refuses such a repository. This trusts only the private build copy, inside the disposable container.
git config --global --add safe.directory "${PWD}"

if ! git rev-parse --git-dir > /dev/null 2>&1; then
  git init -q
  git add -A
  git -c user.name=oss-corpus -c user.email=oss-corpus@localhost commit -q -m "Snapshot of the pinned source"
fi
