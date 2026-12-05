#!/usr/bin/env python3
"""Executable contract for check-agent-doc-refs.py.

Usage: scripts/test_check_agent_doc_refs.py [path/to/check-agent-doc-refs.py]

The pure core, `check`, is held to a naive oracle over generated guidance: which
spans it reports as missing, which exemptions it reports as unneeded or unused, and
on which line, for names and for paths alike; and that nothing inside a fenced code
block is reported. Line-number citations are held to being reported wherever they
appear. The command line is held, in throwaway git repositories, to reading what git
tracks and to its exit statuses.

HYPOTHESIS_PROFILE=explore runs many more examples, randomly; the default is
derandomized so that the flake check gives the same answer every time.
"""

import fnmatch
import importlib.util
import os
import shutil
import subprocess
import sys
import tempfile
import unittest

from hypothesis import HealthCheck, given, settings
from hypothesis import strategies as st

settings.register_profile(
    "deterministic",
    derandomize=True,
    database=None,
    deadline=None,
    suppress_health_check=[HealthCheck.too_slow],
)
settings.register_profile(
    "explore",
    max_examples=2000,
    deadline=None,
    suppress_health_check=[HealthCheck.too_slow],
)
settings.load_profile(os.environ.get("HYPOTHESIS_PROFILE", "deterministic"))

SCRIPT = sys.argv.pop(1) if len(sys.argv) > 1 else os.path.join(os.path.dirname(__file__), "check-agent-doc-refs.py")
def script_text() -> str:
    with open(SCRIPT) as fh:
        return fh.read()


spec = importlib.util.spec_from_file_location("check_agent_doc_refs", SCRIPT)
m = importlib.util.module_from_spec(spec)
spec.loader.exec_module(m)

# Small alphabets, so that generated names often do and often do not exist.
PARTS = ["Foo", "bar", "Baz", "quxQuux", "Zip_zap", "Corge"]
# Each has a capital after its first letter, or an underscore, so is checked on its own.
SINGLES = ["fooBar", "BazQux", "Zip_zap", "quxQuux", "_Grault"]
TOP = ["Alpha", "Beta.Gamma", ".claude"]
SEGMENTS = ["src", "Deep", "skills"]
FILES = ["One.fs", "two.py", "Three.md", "four.json"]


def dotted():
    return st.lists(st.sampled_from(PARTS), min_size=2, max_size=3).flatmap(
        lambda ps: st.sampled_from([".", "::"]).map(lambda sep: sep.join(ps))
    )


def name():
    return st.one_of(st.sampled_from(SINGLES), dotted())


def rel_path():
    return st.tuples(
        st.sampled_from(TOP),
        st.lists(st.sampled_from(SEGMENTS), max_size=2),
        st.sampled_from(FILES),
    ).map(lambda t: "/".join([t[0], *t[1], t[2]]))


def path_span(whole):
    """A path as guidance might name one, made from a file's path `whole`: whole, as a
    tail, as a bare file name, as a directory with or without its slash, or as a glob."""
    return st.one_of(
        whole,
        whole.map(lambda p: p.split("/", 1)[1] if "/" in p else p),
        st.sampled_from(FILES),
        # A tail that cuts a component, which names nothing.
        st.sampled_from(FILES).map(lambda f: f[1:]),
        whole.map(lambda p: p.rsplit("/", 1)[0]),
        whole.map(lambda p: p.rsplit("/", 1)[0] + "/"),
        whole.map(lambda p: p.rsplit("/", 1)[0] + "/*" + p.rsplit(".", 1)[1]),
        # A glob naming directories, and one wrongly naming files as directories.
        whole.map(lambda p: p.rsplit("/", 1)[0].rsplit("/", 1)[0] + "/*/" if p.count("/") >= 2 else p),
        whole.map(lambda p: p.rsplit("/", 1)[0] + "/*" + p.rsplit(".", 1)[1] + "/"),
        # A glob one directory above the file, which a `*` must not reach down into.
        whole.map(lambda p: p.split("/", 1)[0] + "/*." + p.rsplit(".", 1)[1]),
        # A path whose first directory does not exist.
        whole.map(lambda p: "Misspelt/" + p.split("/", 1)[1] if "/" in p else p),
    ).filter(path_shaped)


def path_shaped(p: str) -> bool:
    """What the script takes for a path rather than a name: a slash, or an extension.
    (A bare directory name such as `Alpha` is checked as a name, by `Names`.)"""
    return "/" in p or p.rsplit(".", 1)[-1] in EXTS


def oracle_name_ok(n: str, words: set) -> bool:
    return all(part in words for part in n.replace("::", ".").split("."))


EXTS = {f.rsplit(".", 1)[1] for f in FILES}


def oracle_path_checked(p: str, tracked: frozenset) -> bool:
    """A bare file name, or a path ending in a file extension, is always checked; any
    other path with a slash only when it starts at a directory this repository has,
    since `origin/main` or `lib/` name no file."""
    if "/" not in p or p.rsplit(".", 1)[-1] in EXTS:
        return True
    dir_names = {part for f in tracked for part in f.split("/")[:-1]}
    return p.split("/", 1)[0] in dir_names


# A block is a list of items, one per line: ("span", text), ("exempt", text), ("prose", text).
def block(item_text):
    item = st.one_of(
        item_text.map(lambda t: ("span", t)),
        item_text.map(lambda t: ("exempt", t)),
        st.sampled_from(["plain words here", "a `$VAR` span", "`git log -1`"]).map(lambda t: ("prose", t)),
    )
    return st.lists(item, min_size=1, max_size=5)


def render(blocks_, fenced):
    """Guidance text, with the line on which each item lands."""
    lines = []
    placed = []
    for b_index, b in enumerate(blocks_):
        if lines:
            lines.append("")
        if fenced[b_index]:
            # A blank line inside, so that the fence's own backticks are in a different
            # block from its closing ones and cannot pair up as one span.
            fence = "~~~" if b_index % 2 else "```"
            lines.append(fence + "text")
            for kind, t in b:
                lines.extend([f"`{t}`", ""])
            lines.append(fence)
            continue
        start = len(lines) + 1
        for offset, (kind, t) in enumerate(b):
            lines.append({"span": f"See `{t}` here.", "exempt": f"<!-- external: {t} -->", "prose": t}[kind])
            placed.append((b_index, start + offset, kind, t))
    return "\n".join(lines) + "\n", placed


def oracle(placed, ok, checked):
    """The findings `check` should make, as (line, quoted text, kind of finding)."""
    expected = set()
    by_block = {}
    for b_index, line, kind, t in placed:
        by_block.setdefault(b_index, []).append((line, kind, t))
    for items in by_block.values():
        exempt = {}
        for line, kind, t in items:
            if kind == "exempt":
                exempt.setdefault(t, line)
        used = set()
        for line, kind, t in items:
            if kind != "span" or not checked(t):
                continue
            if t in exempt:
                used.add(t)
                if ok(t):
                    expected.add((line, t, "unneeded"))
            elif not ok(t):
                expected.add((line, t, "missing"))
        for t, line in exempt.items():
            if t not in used:
                expected.add((line, t, "unused"))
    return expected


def kind_of(f) -> str:
    if "is exempted but exists" in f.message:
        return "unneeded"
    if "names no checked span" in f.message:
        return "unused"
    if "line-number citation" in f.message:
        return "citation"
    return "missing"


def actual(findings):
    out = set()
    for f in findings:
        quoted = f.message.split("'")[1]
        out.add((f.line, quoted, kind_of(f)))
    return out


class Names(unittest.TestCase):
    @given(
        st.lists(block(name()), min_size=1, max_size=4).flatmap(
            lambda bs: st.tuples(st.just(bs), st.lists(st.booleans(), min_size=len(bs), max_size=len(bs)))
        ),
        st.sets(st.sampled_from(PARTS + SINGLES)),
    )
    def test_reports_exactly_what_the_oracle_does(self, blocks_and_fences, words):
        blocks_, fenced = blocks_and_fences
        text, placed = render(blocks_, fenced)
        tracked = frozenset(["AGENTS.md", "src/A.fs"])
        findings = m.check({"AGENTS.md": text}, tracked, frozenset(words))
        self.assertTrue(all(f.path == "AGENTS.md" for f in findings))
        expected = oracle(placed, lambda t: oracle_name_ok(t, words), lambda t: True)
        self.assertEqual(actual(findings), expected, text)


def reference_path_ok(p: str, tracked: frozenset) -> bool:
    """Naively: list every file and directory, and every tail of each starting at a
    component boundary, then look the span up."""
    trailing_slash = p.endswith("/")
    p = p.rstrip("/")
    if "*" in p:
        # A `*` matches within one component, as a shell's does; with a trailing slash,
        # the pattern names directories.
        want = p.split("/")
        dirs_ = {"/".join(f.split("/")[:j]) for f in tracked for j in range(1, f.count("/") + 1)}
        paths = dirs_ if trailing_slash else set(tracked) | dirs_
        return any(
            len(parts[i:]) == len(want) and all(fnmatch.fnmatchcase(a, b) for a, b in zip(parts[i:], want))
            for parts in (f.split("/") for f in paths)
            for i in range(len(parts))
        )
    files, dirs = set(), set()
    for f in tracked:
        parts = f.split("/")
        for i in range(len(parts)):
            files.add("/".join(parts[i:]))
            for j in range(i + 1, len(parts)):
                dirs.add("/".join(parts[i:j]))
    return p in dirs or (not trailing_slash and p in files)


class Paths(unittest.TestCase):
    @given(st.sets(rel_path(), max_size=6), st.data())
    def test_reports_exactly_what_the_oracle_does(self, tracked, data):
        # Spans made from tracked files as well as from arbitrary ones, so that a span
        # often names something near what exists: a glob above a tracked file, say.
        whole = st.one_of(rel_path(), st.sampled_from(sorted(tracked))) if tracked else rel_path()
        blocks_ = data.draw(st.lists(block(path_span(whole)), min_size=1, max_size=4))
        tracked = frozenset(tracked)
        text, placed = render(blocks_, [False] * len(blocks_))
        findings = m.check({"CLAUDE.md": text}, tracked, frozenset())
        expected = oracle(
            placed,
            lambda t: reference_path_ok(t, tracked),
            lambda t: oracle_path_checked(t, tracked),
        )
        self.assertEqual(actual(findings), expected, (text, sorted(tracked)))


CITATIONS = ["line 524", "lines ~40", "Line 3", "Foo.fs:12", "bar.py#L9", "#L39", "Foo.fs#L42C3-L42C10", "#L7C1", "Code.fs(524,7)", "`MethodInfo.fs`:715", "NullaryIlOp.fs:~1017-1158", "runtimehandles.cpp:415", "line `42`"]


class Citations(unittest.TestCase):
    @given(
        st.lists(st.sampled_from(["prose", "more prose", "", "```", "`Foo.Bar`"]), max_size=8),
        st.integers(min_value=0, max_value=8),
        st.sampled_from(CITATIONS),
    )
    def test_a_citation_is_reported_on_its_line_even_in_a_fence(self, lines, at, citation):
        at = min(at, len(lines))
        lines = lines[:at] + [f"as at {citation} of it"] + lines[at:]
        text = "\n".join(lines)
        findings = [f for f in m.check({"AGENTS.md": text}, frozenset(), frozenset(["Foo", "Bar"])) if kind_of(f) == "citation"]
        self.assertEqual([f.line for f in findings], [at + 1], text)

    def test_a_bare_extension_names_a_kind_of_file(self):
        text = "Each `.fsproj` lists its files; `.missing.fsproj` is a file name.\n"
        findings = m.check({"AGENTS.md": text}, frozenset(["A/B.fsproj"]), frozenset())
        self.assertEqual([f.message.split("'")[1] for f in findings], [".missing.fsproj"])

    def test_a_citation_wrapped_across_lines_is_reported(self):
        findings = m.check({"AGENTS.md": "As at line\n524 of it.\n"}, frozenset(), frozenset())
        self.assertEqual([(f.line, kind_of(f)) for f in findings], [(1, "citation")])

    def test_a_citation_of_any_tracked_extension_is_reported(self):
        findings = m.check({"AGENTS.md": "See flake.lock:12.\n"}, frozenset(["flake.lock"]), frozenset())
        self.assertEqual([kind_of(f) for f in findings], ["citation"])

    def test_calls_and_ports_are_not_citations(self):
        text = "```csharp\nThread.Sleep(100);\nMath.Max(1,2);\nvar s = $\"{item.Value:0000}\";\nvar t = $\"{item.Value:0.00} and {x.Y:00,0}\";\n```\n\nSee https://example.org:8443/status.\n"
        self.assertEqual(m.check({"AGENTS.md": text}, frozenset(), frozenset()), [])

    def test_a_line_fragment_in_a_url_is_a_citation(self):
        text = "See https://github.com/o/r/blob/main/src/Foo.fs#L42 for it.\n"
        findings = m.check({"AGENTS.md": text}, frozenset(), frozenset())
        self.assertEqual([kind_of(f) for f in findings], ["citation"])
        # A colon after a file in a URL's path is a citation too; only the authority has ports.
        text = "See https://example.org/src/Foo.fs:42 for it.\n"
        findings = m.check({"AGENTS.md": text}, frozenset(), frozenset())
        self.assertEqual([kind_of(f) for f in findings], ["citation"])

    def test_numbers_that_are_not_citations_pass(self):
        text = "Version `10.0.7`, 3 lines of output, an online 5-step guide, `net8.0`, `head --lines 20 log`, at 10.30:15.\n"
        self.assertEqual(m.check({"AGENTS.md": text}, frozenset(), frozenset()), [])


class Spans(unittest.TestCase):
    @given(
        st.text(alphabet="ab `", min_size=1, max_size=12).filter(lambda s: s[0] not in " `" and s[-1] not in " `"),
        st.integers(1, 3),
    )
    def test_a_longer_run_quotes_shorter_backtick_runs(self, content, extra):
        longest = max((len(r) for r in content.replace("a", " ").replace("b", " ").split(" ") if r), default=0)
        run = "`" * (longest + extra)
        self.assertEqual([c.strip() for _, c in m.spans(f"x {run} {content} {run} y")], [content])

    def test_a_longer_fence_holds_a_shorter_one(self):
        text = "````markdown\n```\n`missingName`\n```\n````\nThen `alsoMissing`.\n"
        findings = m.check({"AGENTS.md": text}, frozenset(), frozenset())
        self.assertEqual([(f.line, f.message.split("'")[1]) for f in findings], [(6, "alsoMissing")])

    def test_a_fence_closes_only_without_an_info_string(self):
        text = "```text\n```python\n`missingName`\n```\nThen `alsoMissing`.\n"
        findings = m.check({"AGENTS.md": text}, frozenset(), frozenset())
        self.assertEqual([(f.line, f.message.split("'")[1]) for f in findings], [(5, "alsoMissing")])

    def test_a_fence_may_open_a_list_item(self):
        for marker in ["- ", "* ", "1. ", "2) "]:
            text = f"{marker}```bash\n   `missingInFence`\n   ```\n\nThen `alsoMissing`.\n"
            findings = m.check({"AGENTS.md": text}, frozenset(), frozenset())
            self.assertEqual([(f.line, f.message.split("'")[1]) for f in findings], [(5, "alsoMissing")], marker)

    def test_an_escaped_backtick_opens_nothing(self):
        self.assertEqual([c for _, c in m.spans("a \\` b `c` d")], ["c"])
        # An escaped backslash does not escape the backtick after it.
        self.assertEqual([c for _, c in m.spans("a \\\\`c` d")], ["c"])

    def test_an_exemption_shown_in_code_exempts_nothing(self):
        text = "Write `<!-- external: missingName -->` beside `missingName`.\n"
        findings = m.check({"AGENTS.md": text}, frozenset(), frozenset())
        self.assertEqual([(kind_of(f), f.message.split("'")[1]) for f in findings], [("missing", "missingName")])

    def test_a_leading_dot_slash_is_the_same_path(self):
        tracked = frozenset(["scripts/f.py"])
        text = "`./scripts/f.py` and `./scripts/gone/` and `././f.py`\n"
        findings = m.check({"AGENTS.md": text}, tracked, frozenset())
        self.assertEqual([f.message.split("'")[1] for f in findings], ["./scripts/gone/"])

    def test_every_tracked_extension_marks_a_path(self):
        tracked = frozenset(["flake.lock", "logos/a.png"])
        text = "`typo/flake.lock`, `flake.lock`, `flake.png`\n"
        findings = m.check({"AGENTS.md": text}, tracked, frozenset(["flake"]))
        self.assertEqual(sorted(f.message.split("'")[1] for f in findings), ["flake.png", "typo/flake.lock"])

    def test_an_unclosed_fence_is_reported(self):
        text = "Fine.\n\n```bash\n`hidden`\n"
        findings = m.check({"AGENTS.md": text}, frozenset(), frozenset())
        self.assertEqual([(f.line, "never closes" in f.message) for f in findings], [(3, True)])

    def test_a_glob_with_a_trailing_slash_names_directories(self):
        tracked = frozenset(["Test/sourcesPure/A.cs", "scripts/footprint.py"])
        text = "`Test/sources*/` and `scripts/*.py/`\n"
        findings = m.check({"AGENTS.md": text}, tracked, frozenset())
        self.assertEqual([f.message.split("'")[1] for f in findings], ["scripts/*.py/"])

    def test_dot_slash_alone_is_the_root(self):
        self.assertEqual(m.check({"AGENTS.md": "Run it from `./`.\n"}, frozenset(["a/b.fs"]), frozenset()), [])

    def test_a_glob_without_a_slash_names_files_or_directories(self):
        tracked = frozenset([".claude/skills/a/SKILL.md"])
        self.assertEqual(m.check({"AGENTS.md": "`.claude/skills/*`\n"}, tracked, frozenset()), [])

    def test_an_fsharp_unit_call_is_checked(self):
        words = frozenset(["Mod", "real"])
        text = "`Mod.real ()`, `Mod.real()`, `Mod.gone ()`\n"
        findings = m.check({"AGENTS.md": text}, frozenset(), words)
        self.assertEqual([f.message.split("'")[1] for f in findings], ["Mod.gone ()"])

    def test_an_exemption_names_a_unit_call_without_its_parentheses(self):
        text = "Call `External.lookup ()`. <!-- external: External.lookup -->\n"
        self.assertEqual(m.check({"AGENTS.md": text}, frozenset(), frozenset()), [])

    def test_a_primed_name_is_its_own_name(self):
        findings = m.check({"AGENTS.md": "`Mod.push'`\n"}, frozenset(), frozenset(["Mod", "push"]))
        self.assertEqual([kind_of(f) for f in findings], ["missing"])
        self.assertEqual(m.check({"AGENTS.md": "`Mod.push'`\n"}, frozenset(), frozenset(["Mod", "push'"])), [])

    def test_corpus_words_start_at_a_word_boundary(self):
        words = m.corpus_words("let push' x = 123UL + 0xFF")
        self.assertIn("push'", words)
        self.assertFalse({"push", "UL", "xFF"} & words, words)

    def test_a_quoted_key_is_a_corpus_word(self):
        words = m.corpus_words("os.environ['BUILD_TARGET'] and 'Other_key' and config['Pkg.FeatureSwitch']")
        self.assertTrue({"BUILD_TARGET", "Other_key", "Pkg", "FeatureSwitch"} <= words, words)

    def test_a_non_ascii_capital_marks_a_single_name(self):
        findings = m.check({"AGENTS.md": "`parseÉtat`\n"}, frozenset(), frozenset())
        self.assertEqual([kind_of(f) for f in findings], ["missing"])

    def test_a_path_may_hold_a_plus(self):
        findings = m.check({"AGENTS.md": "`./src/Type+Parser.fs` and `Real+Name.fs`\n"}, frozenset(["src/Real+Name.fs"]), frozenset())
        self.assertEqual([f.message.split("'")[1] for f in findings], ["./src/Type+Parser.fs"])

    def test_an_explicit_relative_path_is_always_checked(self):
        findings = m.check({"AGENTS.md": "Run `./old-tools/`.\n"}, frozenset(["tools/a.fs"]), frozenset())
        self.assertEqual([f.message.split("'")[1] for f in findings], ["./old-tools/"])

    def test_a_call_is_a_name_even_when_it_looks_like_a_file(self):
        self.assertEqual(m.check({"AGENTS.md": "`Api.json ()`\n"}, frozenset(), frozenset(["Api", "json"])), [])
        findings = m.check({"AGENTS.md": "`Api.json ()`\n"}, frozenset(["Api.json"]), frozenset())
        self.assertEqual([kind_of(f) for f in findings], ["missing"])

    def test_a_trailing_slash_names_a_directory(self):
        tracked = frozenset(["scripts/footprint.py"])
        text = "`scripts/footprint.py/` and `scripts/`\n"
        findings = m.check({"AGENTS.md": text}, tracked, frozenset())
        self.assertEqual([f.message.split("'")[1] for f in findings], ["scripts/footprint.py/"])

    def test_an_unmatched_run_is_text(self):
        self.assertEqual([c for _, c in m.spans("a `` b `c` d")], ["c"])

    def test_a_span_crossing_a_line_break_does_not_shift_later_spans(self):
        text = "Call `a\nb` then `missingName`.\n"
        self.assertEqual([(f.line, kind_of(f)) for f in m.check({"AGENTS.md": text}, frozenset(), frozenset())], [(2, "missing")])


class CommandLine(unittest.TestCase):
    def tempdir(self) -> str:
        d = tempfile.mkdtemp()
        self.addCleanup(shutil.rmtree, d, ignore_errors=True)
        return d

    def run_in(self, files):
        d = self.tempdir()
        env = {**os.environ, "GIT_CONFIG_GLOBAL": "/dev/null", "GIT_CONFIG_NOSYSTEM": "1"}
        subprocess.run(["git", "init", "-q", d], check=True, env=env)
        for path, text in files.items():
            os.makedirs(os.path.dirname(os.path.join(d, path)), exist_ok=True)
            with open(os.path.join(d, path), "w") as fh:
                fh.write(text)
        subprocess.run(["git", "-C", d, "add", "-A"], check=True, env=env)
        return d, subprocess.run([sys.executable, SCRIPT, "--root", d], capture_output=True, text=True)

    def test_reads_tracked_guidance_and_corpus(self):
        d, r = self.run_in(
            {
                "src/Code.fs": "let concretizeType x = x\n",
                "AGENTS.md": "Use `concretizeType`, not `concretiseType`, from `Code.fs`.\n",
                "docs/plan.md": "concretiseType\n",
                ".claude/skills/s/SKILL.md": "See `src/Gone.fs`.\n",
            }
        )
        self.assertEqual(r.returncode, 1, r)
        self.assertEqual(
            r.stdout.splitlines(),
            [
                ".claude/skills/s/SKILL.md:1: 'src/Gone.fs': no tracked file or directory",
                "AGENTS.md:1: 'concretiseType': no such name in the repository",
            ],
        )

    def test_untracked_files_are_neither_guidance_nor_corpus(self):
        d, r = self.run_in({"src/Code.fs": "let a = 1\n", "AGENTS.md": "Nothing to check.\n"})
        with open(os.path.join(d, "CLAUDE.md"), "w") as fh:
            fh.write("`missingName`\n")
        with open(os.path.join(d, "src", "Extra.fs"), "w") as fh:
            fh.write("let fooBar = 1\n")
        r = subprocess.run([sys.executable, SCRIPT, "--root", d], capture_output=True, text=True)
        self.assertEqual((r.returncode, r.stdout), (0, ""))
        with open(os.path.join(d, "AGENTS.md"), "w") as fh:
            fh.write("`fooBar`\n")
        r = subprocess.run([sys.executable, SCRIPT, "--root", d], capture_output=True, text=True)
        self.assertEqual(r.returncode, 1, r)

    def test_the_checks_own_files_are_not_evidence(self):
        # Their docstrings and fixtures name things that exist nowhere else.
        script = script_text()
        d, r = self.run_in(
            {
                "scripts/check-agent-doc-refs.py": script,
                "scripts/test_check_agent_doc_refs.py": "concretiseType\n",
                "AGENTS.md": "`reportsBirthTime` and `concretiseType`\n",
            }
        )
        self.assertEqual(r.returncode, 1, r)
        self.assertEqual(len(r.stdout.splitlines()), 2, r.stdout)

    def test_a_tracked_symlink_is_not_evidence(self):
        # A link to an untracked file would count locally and dangle in a clean checkout.
        d, r = self.run_in({"AGENTS.md": "`fooBar`\n", "src/A.fs": "let a = 1\n"})
        with open(os.path.join(d, "generated.fs"), "w") as fh:
            fh.write("let fooBar = 1\n")
        os.symlink("../generated.fs", os.path.join(d, "src", "Link.fs"))
        subprocess.run(["git", "-C", d, "add", "src/Link.fs"], check=True)
        r = subprocess.run([sys.executable, SCRIPT, "--root", d], capture_output=True, text=True)
        self.assertEqual(r.stdout.splitlines(), ["AGENTS.md:1: 'fooBar': no such name in the repository"])

    def test_guidance_that_is_a_symlink_is_reported(self):
        d, r = self.run_in({"docs/dev.md": "`missingName`\n", "src/A.fs": "let a = 1\n"})
        os.symlink("docs/dev.md", os.path.join(d, "AGENTS.md"))
        subprocess.run(["git", "-C", d, "add", "AGENTS.md"], check=True)
        r = subprocess.run([sys.executable, SCRIPT, "--root", d], capture_output=True, text=True)
        self.assertEqual(r.returncode, 1, r)
        self.assertEqual(len(r.stdout.splitlines()), 1, r.stdout)
        self.assertIn("symlink", r.stdout)

    def test_guidance_that_is_not_utf8_text_is_reported(self):
        d, r = self.run_in({"src/A.fs": "let a = 1\n", "AGENTS.md": ""})
        with open(os.path.join(d, "AGENTS.md"), "wb") as fh:
            fh.write("Use `missingName`.\n".encode("utf-16"))
        subprocess.run(["git", "-C", d, "add", "AGENTS.md"], check=True)
        r = subprocess.run([sys.executable, SCRIPT, "--root", d], capture_output=True, text=True)
        self.assertEqual(r.returncode, 1, r)
        self.assertIn("AGENTS.md:1:", r.stdout)

    def test_a_file_deleted_from_the_work_tree_does_not_exist(self):
        d, r = self.run_in({"src/Old.fs": "let a = 1\n", "AGENTS.md": "`Old.fs`\n"})
        self.assertEqual(r.returncode, 0, r)
        os.rename(os.path.join(d, "src", "Old.fs"), os.path.join(d, "src", "New.fs"))
        r = subprocess.run([sys.executable, SCRIPT, "--root", d], capture_output=True, text=True)
        self.assertEqual(r.stdout.splitlines(), ["AGENTS.md:1: 'Old.fs': no tracked file or directory"])

    def test_a_unicode_identifier_is_found_in_source(self):
        d, r = self.run_in({"src/A.fs": "let parseRésumé x = x\n", "AGENTS.md": "`parseRésumé`\n"})
        self.assertEqual((r.returncode, r.stdout), (0, ""))

    def test_a_sparse_checkout_is_refused(self):
        d, r = self.run_in({"src/A.fs": "let a = 1\n", "AGENTS.md": "`missingName`\n"})
        env = {**os.environ, "GIT_CONFIG_GLOBAL": "/dev/null", "GIT_CONFIG_NOSYSTEM": "1"}
        subprocess.run(["git", "-C", d, "-c", "user.name=t", "-c", "user.email=t@t", "commit", "-qm", "x"], check=True, env=env)
        subprocess.run(["git", "-C", d, "sparse-checkout", "set", "--no-cone", "/src/"], check=True, env=env)
        r = subprocess.run([sys.executable, SCRIPT, "--root", d], capture_output=True, text=True)
        self.assertEqual(r.returncode, 2, r)

    def test_codex_skills_are_guidance(self):
        d, r = self.run_in({"src/A.fs": "let a = 1\n", ".agents/skills/s/SKILL.md": "`missingName`\n"})
        self.assertEqual(r.stdout.splitlines(), [".agents/skills/s/SKILL.md:1: 'missingName': no such name in the repository"])

    def test_a_root_inside_the_work_tree_checks_the_whole_tree(self):
        d, r = self.run_in({"src/A.fs": "let a = 1\n", "AGENTS.md": "`missingName`\n"})
        r = subprocess.run([sys.executable, SCRIPT, "--root", os.path.join(d, "src")], capture_output=True, text=True)
        self.assertEqual(r.stdout.splitlines(), ["AGENTS.md:1: 'missingName': no such name in the repository"])

    def test_a_bare_repository_exits_two(self):
        d = self.tempdir()
        subprocess.run(["git", "init", "-q", "--bare", d], check=True)
        r = subprocess.run([sys.executable, SCRIPT, "--root", d], capture_output=True, text=True)
        self.assertEqual(r.returncode, 2, r)

    def test_clean_guidance_exits_zero(self):
        d, r = self.run_in({"src/Code.fs": "let concretizeType x = x\n", "AGENTS.md": "`concretizeType`\n"})
        self.assertEqual((r.returncode, r.stdout), (0, ""))

    def test_isolated_python_finds_the_scripts_repository(self):
        # With no --root, the script checks the repository it lives in, which python3 -I does not
        # put on sys.path.
        d, r = self.run_in({"src/A.fs": "let a = 1\n", "AGENTS.md": "`missingName`\n", "scripts/check.py": script_text()})
        r = subprocess.run([sys.executable, "-I", os.path.join(d, "scripts", "check.py")], capture_output=True, text=True, cwd=self.tempdir())
        self.assertEqual(r.stdout.splitlines(), ["AGENTS.md:1: 'missingName': no such name in the repository"], r.stderr)

    def test_not_a_work_tree_exits_two(self):
        d = self.tempdir()
        r = subprocess.run([sys.executable, SCRIPT, "--root", d], capture_output=True, text=True, env={**os.environ, "GIT_CEILING_DIRECTORIES": os.path.dirname(d)})
        self.assertEqual(r.returncode, 2, r)


if __name__ == "__main__":
    unittest.main()
