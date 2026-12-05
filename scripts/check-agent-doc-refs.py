#!/usr/bin/env python3
"""Check that the agent guidance names only things that exist in this repository.

Agent guidance (every tracked `AGENTS.md` and `CLAUDE.md`, and every Markdown file
under `.claude/skills/` or `.agents/skills/`) is read by agents who act on it without checking, so a name
in it that has been renamed or deleted sends them looking for something that is not
there. This script reports, as `path:line: message`:

  1. An inline code span (text between backticks, outside fenced code blocks) that
     names something which does not exist:
       * a path (a span containing `/`, or ending in a file extension this repository
         uses) that is neither a tracked file, the tail of one, nor a tracked
         directory or the tail of one; a span with a `*` must match at least one
         tracked file or tail, a `*` matching within one component as a shell's
         does. A path with a `/` and no file extension is checked only when its
         first component is the name of a tracked directory, since `origin/main`,
         `dotnet/runtime` or `bin/` name no file here; a path spelt with a leading
         `./` is always checked, without it;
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
  4. A fence that never closes, after which nothing would be checked, and guidance
     that is a symlink, which is not read.

Markdown containers are not tracked: a fence inside a blockquote (`> ~~~`) is not
recognised, so names inside it are checked; an indented code block holding a
fence's backticks is taken for a fence, which is then reported as never closing; and
a stray backtick at the end of one list item can pair with one in the next. A `..` in a path is not resolved, so name
a path from the repository root.

"Occurs as a word" is deliberately weak: a part that occurs anywhere counts, so a
name moved to another file, or a part that coincides with an unrelated word, passes.
What it catches is a name that has gone from the repository entirely.

A name that legitimately lives elsewhere (in the WoofWare.PosixKernel package, in
CoreLib's internals, in a file the runtime writes) is exempted beside its use, by an
HTML comment in the same block (a run of non-blank lines):

    <!-- external: reportsBirthTime creatingOpenRules -->

Each word of the comment is the exact text of one span in that block (a call spelt
`f ()` is exempted as `f`). An exemption
that names no span in its block, or a span that would pass anyway, is reported, so
that exemptions are removed with the text they excused.

Usage:
  scripts/check-agent-doc-refs.py [--root DIR]

Exit status: 0 when nothing is reported, 1 when something is, 2 on a usage error, or
when DIR is not in a git work tree or is in a sparse one.
"""

import argparse
import fnmatch
import os
import re
import subprocess
import sys
from dataclasses import dataclass

EXTENSIONS = frozenset(
    "c cs csproj fs fsi fsproj fsx h json md nix props py river sh slnx targets toml tsv txt yaml yml".split()
)
# One identifier grammar for the names in spans and the words of the corpus: a letter or
# underscore, then letters, digits, underscores or F#'s apostrophes (`push'` is a name of its
# own), in Unicode's sense.
IDENT = r"[^\W\d][\w']*"
# A corpus word starts at a word boundary, so that `123UL` and `0xFF` are not evidence for `UL`
# or `xFF`. One opened by a quote (`'BUILD_TARGET'`) is closed by its trailing apostrophe rather
# than primed by it.
WORD = re.compile(r"(?<!\w)('?)(" + IDENT + r")")


# The text between a pair of single quotes on one line, such as a configuration key.
QUOTED = re.compile(r"'([^'\n]+)'")


def corpus_words(text: str) -> set:
    """Every word in a corpus file's text that counts as evidence that a name exists. The words
    inside single quotes count as well, without the closing quote, so `'Pkg.FeatureSwitch'` is
    evidence for `FeatureSwitch` while `push'` outside quotes stays primed."""
    words = {m.group(2).rstrip("'") if m.group(1) else m.group(2) for m in WORD.finditer(text)}
    for q in QUOTED.finditer(text):
        words.update(m.group(2) for m in WORD.finditer(q.group(1)))
    return words
DOTTED = re.compile(IDENT + r"(?:(?:\.|::)" + IDENT + r")+")
SINGLE = re.compile(IDENT)
PATH = re.compile(r"[\w.*/+-]+")
EXEMPTION = re.compile(r"<!--\s*external:([^>]*?)-->")
def line_citations(text: str, extensions: frozenset):
    """Yield the offset and text of each line-number citation in `text`: `line 42` (or
    `` line `42` ``) in prose, but not the option `--lines 20`; `file.ext:42` or
    `file.ext#L42` after any file name, including one outside this repository such as an
    upstream `.cpp`, but not a URL's port (a `#L42` in a URL's path is a citation); a bare `#L42` fragment; and a compiler's
    `File.fs(42,7)` after one of `extensions`, which a method call such as
    `Math.Max(1,2)` is not."""
    pattern = re.compile(
        r"(?P<prose>(?<![-\w])lines?\s+`?~?\d+)"
        r"|(?P<file>\.[A-Za-z][A-Za-z0-9]*`?(?::~?\d+|#L\d+(?:C\d+)?))"
        r"|(?P<compiler>\.(?:" + "|".join(sorted(map(re.escape, extensions))) + r")`?\(\d+,\d+)"
        r"|(?P<fragment>#L\d+(?:C\d+)?)",
        re.IGNORECASE,
    )
    for m in pattern.finditer(text):
        if m.group("file"):
            # Inside an interpolation hole on its line, the colon starts a format specifier, as in
            # {item.Value:0000} or {item.Value:0.00}.
            line_start = text.rfind("\n", 0, m.start()) + 1
            line_end = text.find("\n", m.end())
            before = text[line_start : m.start()]
            after = text[m.end() : line_end if line_end >= 0 else len(text)]
            if before.rfind("{") > before.rfind("}") and "}" in after:
                continue
        if m.group("file") and ":" in m.group("file"):
            token_start = max(text.rfind(c, 0, m.start()) for c in " \t\n") + 1
            before = text[token_start : m.start()]
            if "://" in before and "/" not in before.split("://", 1)[1]:
                continue  # a URL's host and port, before any path in it
        yield m.start(), m.group(0)

# A fence may open a list item, after its marker.
FENCE_OPEN = re.compile(r"^\s*(?:(?:[-*+]|\d{1,9}[.)])\s+)*(`{3,}|~{3,})(.*)$")
FENCE_CLOSE = re.compile(r"^\s*(`{3,}|~{3,})\s*$")


@dataclass(frozen=True, order=True)
class Finding:
    path: str
    line: int
    message: str

    def render(self) -> str:
        return f"{self.path}:{self.line}: {self.message}"


def is_guidance(path: str) -> bool:
    name = path.rsplit("/", 1)[-1]
    in_skills = path.startswith((".claude/skills/", ".agents/skills/"))
    return name in ("AGENTS.md", "CLAUDE.md") or (in_skills and path.endswith(".md"))


# This check's own docstring and test fixtures name things that exist nowhere else.
OWN_FILES = frozenset(["scripts/check-agent-doc-refs.py", "scripts/test_check_agent_doc_refs.py"])


def is_corpus(path: str) -> bool:
    """Whether a tracked file's words count as evidence that a name exists."""
    return not path.endswith(".md") and not path.startswith("docs/") and path not in OWN_FILES


def blank_fences(text: str):
    """The text with every fenced code block's lines emptied, keeping line numbers, and the
    line on which a fence that never closes opened (or None).

    As CommonMark has it, a fence opens on a run of three or more backticks or tildes
    (a backtick fence's info string may not contain a backtick), and closes on a bare
    run of the same character at least as long."""
    out = []
    fenced_by = None
    opened_on = None
    for number, line in enumerate(text.split("\n"), 1):
        if fenced_by is None:
            m = FENCE_OPEN.match(line)
            if m and not (m.group(1)[0] == "`" and "`" in m.group(2)):
                fenced_by = m.group(1)
                opened_on = number
                out.append("")
            else:
                out.append(line)
        else:
            m = FENCE_CLOSE.match(line)
            if m and m.group(1)[0] == fenced_by[0] and len(m.group(1)) >= len(fenced_by):
                fenced_by = None
            out.append("")
    return "\n".join(out), (opened_on if fenced_by is not None else None)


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
    length, as CommonMark has it; an unmatched opening run is literal text, and so is
    a backtick escaped by a backslash outside a span."""
    i = 0
    while i < len(block):
        if block[i] != "`":
            i += 1
            continue
        backslashes = 0
        while backslashes < i and block[i - 1 - backslashes] == "\\":
            backslashes += 1
        if backslashes % 2 == 1:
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


def classify(content: str, extensions: frozenset):
    """('path' | 'dotted' | 'single' | None, normalised text) for one span, where
    `extensions` are those that mark a file name."""
    t = content.strip()
    if not t or t[0] in "$~/" or "://" in t:
        return None, t
    is_call = t.endswith("()")
    if is_call:
        t = t[:-2].rstrip()  # F# spells a unit call `f ()`; a call names a member, never a file
    has_extension = "." in t and t.rsplit(".", 1)[1] in extensions
    if has_extension and t.rsplit(".", 1)[0] == "":
        return None, t  # `.fsproj` names a kind of file, not a file
    if not is_call and PATH.fullmatch(t) and ("/" in t or has_extension):
        return "path", t
    if DOTTED.fullmatch(t):
        return "dotted", t
    if SINGLE.fullmatch(t) and (any(c.isupper() for c in t[1:]) or "_" in t):
        return "single", t
    return None, t


def path_exists(t: str, tracked: frozenset, directories: frozenset) -> bool:
    # A trailing slash names a directory, so only directories can satisfy it.
    candidates = directories if t.endswith("/") else tracked | directories
    if t.endswith("/") and "*" not in t:
        t = t.rstrip("/")
        return t in directories or any(d.endswith("/" + t) for d in directories)
    t = t.rstrip("/")
    if "*" in t:
        want = t.split("/")
        for f in candidates:
            parts = f.split("/")
            tail = parts[len(parts) - len(want) :]
            if len(tail) == len(want) and all(fnmatch.fnmatchcase(a, b) for a, b in zip(tail, want)):
                return True
        return False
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
    basenames = (f.rsplit("/", 1)[-1] for f in tracked)
    extensions = EXTENSIONS | frozenset(b.rsplit(".", 1)[1] for b in basenames if b.rsplit(".", 1)[0] not in ("", b))
    findings = []
    for path, text in guidance.items():
        for offset, cited in line_citations(text, extensions):
            line = text.count("\n", 0, offset) + 1
            findings.append(Finding(path, line, f"line-number citation {cited!r}; name the definition instead"))
        unfenced, unclosed = blank_fences(text)
        if unclosed is not None:
            findings.append(Finding(path, unclosed, "this fence never closes, so nothing after it is checked"))
        for first, block in blocks(unfenced):
            found_spans = list(spans(block))
            # An exemption shown inside code, as documentation of the syntax, exempts nothing.
            outside_code = list(block)
            for offset, content in found_spans:
                run = len(block[offset:]) - len(block[offset:].lstrip("`"))
                outside_code[offset : offset + 2 * run + len(content)] = " " * (2 * run + len(content))
            exempt = {}
            for m in EXEMPTION.finditer("".join(outside_code)):
                for name in m.group(1).split():
                    exempt.setdefault(name, first + block.count("\n", 0, m.start()))
            used = set()
            for offset, content in found_spans:
                kind, t = classify(content, extensions)
                explicit = kind == "path" and t.startswith("./")
                while kind == "path" and t.startswith("./"):
                    t = t[2:]
                if kind == "path" and t == "":
                    continue  # `./`, the repository's root
                if kind is None or (
                    kind == "path"
                    and not explicit
                    and "/" in t
                    and t.rsplit(".", 1)[-1] not in extensions
                    and t.split("/", 1)[0] not in directory_names
                ):
                    continue
                line = first + block.count("\n", 0, offset)
                ok = path_exists(t, tracked, directories) if kind == "path" else name_exists(kind, t, words)
                key = content.strip()
                if key not in exempt and kind != "path" and t in exempt:
                    key = t  # `f ()` is exempted as `f`, since an exemption's words are split on spaces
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
    """A tracked file's text, or None for a binary file, a submodule, a file deleted from the
    work tree, or a symlink: git tracks a link's target name, and what it points at may be
    untracked here and absent in a clean checkout."""
    if os.path.islink(f"{root}/{path}"):
        return None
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
    start = args.root if args.root is not None else os.path.dirname(os.path.abspath(__file__))
    # The top of the work tree holding `start`: `git ls-files` lists only what is below its
    # current directory, and lists nothing at all in a bare repository.
    try:
        toplevel = subprocess.run(["git", "-C", start, "rev-parse", "--show-toplevel"], capture_output=True, text=True)
    except (FileNotFoundError, NotADirectoryError) as e:
        print(f"cannot run git in {start!r}: {e}", file=sys.stderr)
        return 2
    root = toplevel.stdout.strip()
    if toplevel.returncode != 0 or not root:
        print(f"not inside a git work tree: {start!r} ({toplevel.stderr.strip()})", file=sys.stderr)
        return 2
    # A sparse checkout leaves tracked files out of the work tree on purpose, and they would
    # read as deleted: guidance among them would go unchecked.
    listing = subprocess.run(["git", "-C", root, "ls-files", "-t", "-z"], capture_output=True, check=True).stdout
    if any(entry.startswith(b"S ") for entry in listing.split(b"\0")):
        print(f"{root!r} is a sparse checkout; run the check in a full one", file=sys.stderr)
        return 2
    # An entry deleted from the work tree but not from the index no longer exists here.
    tracked = [p for p in git_tracked(root) if os.path.lexists(f"{root}/{p}")]
    guidance = {}
    unreadable = []
    words = set()
    for path in tracked:
        if is_guidance(path):
            if os.path.islink(f"{root}/{path}"):
                continue  # reported below
            with open(f"{root}/{path}", "rb") as fh:
                data = fh.read()
            text = None
            if b"\0" not in data:
                try:
                    text = data.decode("utf-8")
                except UnicodeDecodeError:
                    pass
            if text is None:
                unreadable.append(Finding(path, 1, "this guidance is not UTF-8 text, so the check cannot read it"))
            else:
                guidance[path] = text
        elif is_corpus(path):
            text = read_text(root, path)
            if text is not None:
                words.update(corpus_words(text))
    findings = check(guidance, frozenset(tracked), frozenset(words))
    findings += unreadable
    findings += [
        Finding(path, 1, "this guidance is a symlink, which the check does not read; make it a regular file")
        for path in tracked
        if is_guidance(path) and os.path.islink(f"{root}/{path}")
    ]
    findings.sort()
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
