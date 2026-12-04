#!/usr/bin/env python3
"""Check that the agent guidance names only things that exist in this repository.

Agent guidance (every tracked `AGENTS.md` and `CLAUDE.md`, and every Markdown file
under `.claude/skills/`) is read by agents who act on it without checking, so a name
in it that has been renamed or deleted sends them looking for something that is not
there. This script reports, as `path:line: message`:

  1. An inline code span (text between backticks, outside fenced code blocks) that
     names something which does not exist:
       * a path (a span containing `/`, or ending in a file extension this repository
         uses) that is neither a tracked file, the tail of one, nor a tracked
         directory or the tail of one; a span with a `*` must match at least one
         tracked file or tail. A path with a `/` is checked only when its first
         component is the name of a tracked directory, since `origin/main`,
         `dotnet/runtime` or `bin/` name no file here; a bare file name is always
         checked;
       * a dotted name (`A.b`, `A.B.c`, `T::m`) any of whose parts never occurs as a
         word in a tracked file other than Markdown, `docs/`, and this check's own
         two files;
       * a single name with a capital after its first letter, or an underscore
         (`concretizeType`, `TestPureCases`, `_LoadedAssemblies`), that never occurs
         as such a word.
     A span is not checked if it is anything else (a command, a code fragment, an
     English word, a bare extension such as `.fsproj`), if it starts with `$`, `~`
     or `/`, or if it contains `://`.
  2. A line-number citation anywhere in the text (`line 524`, `lines ~40`,
     `Foo.fs:12`, `#L39`). Line numbers go stale on the next edit above them, and
     no exemption is accepted: name the function instead.
  3. An exemption that excuses nothing (below).

"Occurs as a word" is deliberately weak: a part that occurs anywhere counts, so a
name moved to another file, or a part that coincides with an unrelated word, passes.
What it catches is a name that has gone from the repository entirely.

A name that legitimately lives elsewhere (in the WoofWare.PosixKernel package, in
CoreLib's internals, in a file the runtime writes) is exempted beside its use, by an
HTML comment in the same block (a run of non-blank lines):

    <!-- external: reportsBirthTime creatingOpenRules -->

Each word of the comment is the exact text of one span in that block. An exemption
that names no span in its block, or a span that would pass anyway, is reported, so
that exemptions are removed with the text they excused.

Usage:
  scripts/check-agent-doc-refs.py [--root DIR]

Exit status: 0 when nothing is reported, 1 when something is, 2 on a usage error or
when DIR is not a git work tree.
"""

import argparse
import fnmatch
import re
import subprocess
import sys
from dataclasses import dataclass

EXTENSIONS = frozenset(
    "c cs csproj fs fsi fsproj fsx h json md nix props py river sh slnx targets toml tsv txt yaml yml".split()
)
WORD = re.compile(r"[A-Za-z_][A-Za-z0-9_]*")
DOTTED = re.compile(r"[A-Za-z_]\w*(?:(?:\.|::)[A-Za-z_]\w*)+")
SINGLE = re.compile(r"[A-Za-z_]\w*")
PATH = re.compile(r"[\w.*/-]+")
EXEMPTION = re.compile(r"<!--\s*external:([^>]*?)-->")
LINE_CITATION = re.compile(
    r"\blines? ~?\d+|\.(?:" + "|".join(sorted(EXTENSIONS)) + r")(?::\d+|#L\d+)\b|#L\d+\b",
    re.IGNORECASE,
)
FENCE = re.compile(r"^\s*(```|~~~)")


@dataclass(frozen=True, order=True)
class Finding:
    path: str
    line: int
    message: str

    def render(self) -> str:
        return f"{self.path}:{self.line}: {self.message}"


def is_guidance(path: str) -> bool:
    name = path.rsplit("/", 1)[-1]
    return name in ("AGENTS.md", "CLAUDE.md") or (path.startswith(".claude/skills/") and path.endswith(".md"))


# This check's own docstring and test fixtures name things that exist nowhere else.
OWN_FILES = frozenset(["scripts/check-agent-doc-refs.py", "scripts/test_check_agent_doc_refs.py"])


def is_corpus(path: str) -> bool:
    """Whether a tracked file's words count as evidence that a name exists."""
    return not path.endswith(".md") and not path.startswith("docs/") and path not in OWN_FILES


def blank_fences(text: str) -> str:
    """The text with every fenced code block's lines emptied, keeping line numbers."""
    out = []
    fenced_by = None
    for line in text.split("\n"):
        m = FENCE.match(line)
        if fenced_by is None:
            if m:
                fenced_by = m.group(1)
                out.append("")
            else:
                out.append(line)
        else:
            if m and m.group(1) == fenced_by:
                fenced_by = None
            out.append("")
    return "\n".join(out)


def blocks(text: str):
    """Yield (first line number, block text) for each run of non-blank lines."""
    start = None
    lines = text.split("\n")
    for i, line in enumerate(lines + [""], 1):
        if line.strip():
            if start is None:
                start = i
        elif start is not None:
            yield start, "\n".join(lines[start - 1 : i - 1])
            start = None


def spans(block: str):
    """Yield (offset, content) for each inline code span in a block.

    A span opens with a run of backticks and closes at the next run of the same
    length, as CommonMark has it; an unmatched opening run is literal text."""
    i = 0
    while i < len(block):
        if block[i] != "`":
            i += 1
            continue
        j = i
        while j < len(block) and block[j] == "`":
            j += 1
        run = block[i:j]
        k = j
        close = -1
        while k < len(block):
            if block[k] == "`":
                m = k
                while m < len(block) and block[m] == "`":
                    m += 1
                if m - k == len(run):
                    close = k
                    break
                k = m
            else:
                k += 1
        if close < 0:
            i = j
            continue
        yield i, block[j:close]
        i = close + len(run)


def classify(content: str):
    """('path' | 'dotted' | 'single' | None, normalised text) for one span."""
    t = content.strip()
    if not t or t[0] in "$~/" or "://" in t:
        return None, t
    if t.endswith("()"):
        t = t[:-2]
    has_extension = "." in t and t.rsplit(".", 1)[1] in EXTENSIONS
    if has_extension and t.rsplit(".", 1)[0] == "":
        return None, t  # `.fsproj` names a kind of file, not a file
    if PATH.fullmatch(t) and ("/" in t or has_extension):
        return "path", t
    if DOTTED.fullmatch(t):
        return "dotted", t
    if SINGLE.fullmatch(t) and (re.search(r"[A-Z]", t[1:]) or "_" in t):
        return "single", t
    return None, t


def path_exists(t: str, tracked: frozenset, directories: frozenset) -> bool:
    t = t.rstrip("/")
    if "*" in t:
        return any(fnmatch.fnmatchcase(f, t) or fnmatch.fnmatchcase(f, "*/" + t) for f in tracked)
    if t in tracked or t in directories:
        return True
    suffix = "/" + t
    return any(f.endswith(suffix) for f in tracked) or any(d.endswith(suffix) for d in directories)


def name_exists(kind: str, t: str, words: frozenset) -> bool:
    if kind == "single":
        return t in words
    return all(part in words for part in re.split(r"\.|::", t))


def check(guidance: dict, tracked: frozenset, words: frozenset) -> list:
    """Every finding for the given guidance files.

    `guidance` maps a path to its text; `tracked` is every tracked file; `words` is
    every word in the corpus files."""
    directories = frozenset(f.rsplit("/", i)[0] for f in tracked for i in range(1, f.count("/") + 1))
    directory_names = frozenset(part for f in tracked for part in f.split("/")[:-1])
    findings = []
    for path, text in guidance.items():
        for m in LINE_CITATION.finditer(text):
            line = text.count("\n", 0, m.start()) + 1
            findings.append(Finding(path, line, f"line-number citation {m.group(0)!r}; name the definition instead"))
        unfenced = blank_fences(text)
        for first, block in blocks(unfenced):
            exempt = {}
            for m in EXEMPTION.finditer(block):
                for name in m.group(1).split():
                    exempt.setdefault(name, first + block.count("\n", 0, m.start()))
            used = set()
            for offset, content in spans(block):
                kind, t = classify(content)
                if kind is None or (kind == "path" and "/" in t and t.split("/", 1)[0] not in directory_names):
                    continue
                line = first + block.count("\n", 0, offset)
                ok = path_exists(t, tracked, directories) if kind == "path" else name_exists(kind, t, words)
                key = content.strip()
                if key in exempt:
                    if ok:
                        findings.append(Finding(path, line, f"{key!r} is exempted but exists; remove the exemption"))
                    used.add(key)
                elif not ok:
                    what = "no tracked file or directory" if kind == "path" else "no such name in the repository"
                    findings.append(Finding(path, line, f"{key!r}: {what}"))
            for name, line in exempt.items():
                if name not in used:
                    findings.append(Finding(path, line, f"exemption {name!r} names no checked span in its block"))
    return sorted(findings)


def git_tracked(root: str) -> list:
    out = subprocess.run(["git", "-C", root, "ls-files", "-z"], capture_output=True, check=True).stdout
    return [p for p in out.decode("utf-8").split("\0") if p]


def read_text(root: str, path: str):
    try:
        with open(f"{root}/{path}", "rb") as fh:
            data = fh.read()
    except (FileNotFoundError, IsADirectoryError):
        return None  # tracked but deleted in the work tree, or a submodule
    if b"\0" in data:
        return None
    return data.decode("utf-8", errors="replace")


def main(argv) -> int:
    parser = argparse.ArgumentParser(description=__doc__.split("\n", 1)[0])
    parser.add_argument("--root", default=None, help="the work tree to check (default: this script's repository)")
    args = parser.parse_args(argv)
    root = args.root
    if root is None:
        root = subprocess.run(
            ["git", "-C", sys.path[0] or ".", "rev-parse", "--show-toplevel"], capture_output=True, text=True
        ).stdout.strip()
    try:
        tracked = git_tracked(root)
    except (subprocess.CalledProcessError, FileNotFoundError, NotADirectoryError) as e:
        print(f"not a git work tree: {root!r} ({e})", file=sys.stderr)
        return 2
    guidance = {}
    words = set()
    for path in tracked:
        if is_guidance(path):
            text = read_text(root, path)
            if text is not None:
                guidance[path] = text
        elif is_corpus(path):
            text = read_text(root, path)
            if text is not None:
                words.update(WORD.findall(text))
    findings = check(guidance, frozenset(tracked), frozenset(words))
    for f in findings:
        print(f.render())
    if findings:
        print(
            f"{len(findings)} finding(s). Fix the name, or exempt one that lives outside this repository "
            "with <!-- external: NAME --> in the same block; this script's docstring says what is checked.",
            file=sys.stderr,
        )
    return 1 if findings else 0


if __name__ == "__main__":
    sys.exit(main(sys.argv[1:]))
