#!/usr/bin/env python3
"""Release gate for the Azure API Management policy. Exits non-zero on any failure.

    python3 tools/check-package.py            # static checks only
    python3 tools/check-package.py --tests    # and the offline policy tests (needs the .NET SDK)

Checks:
  * each fragment is well-formed once its expressions are escaped, has <fragment>
    as its root, and has no section tags or <base/> (API Management refuses both
    in a fragment)
  * no "//" comment inside an expression: XML turns the newlines of an attribute
    into spaces, so a line comment would swallow the rest of the expression
  * the text is ASCII, so nothing invisible or invalid in XML reaches the gateway
  * only the named values the Bicep template creates are referenced
  * sizes: a fragment under 512 KiB (policy limit) and under 131,072 characters
    (Bicep loadTextContent limit)
  * one version everywhere
  * no credential-looking text in the shipped files
"""
import re
import subprocess
import sys
import xml.etree.ElementTree as ET
from pathlib import Path

ROOT = Path(__file__).resolve().parent.parent
FRAGMENTS = {"reva-authorize": ROOT / "policy/reva-authorize.xml", "reva-summarize": ROOT / "policy/reva-summarize.xml"}
EXAMPLES = sorted((ROOT / "examples").glob("*.xml"))
BICEP = ROOT / "deploy/main.bicep"
SHIPPED = list(FRAGMENTS.values()) + EXAMPLES + [BICEP, ROOT / "README.md", ROOT / "CHANGELOG.md"]
NAMED_VALUES = {"reva-auth-token"}
SECTION_TAGS = {"inbound", "backend", "outbound", "on-error", "base", "policies"}

failures = []


def fail(msg):
    failures.append(msg)


def match_expression(s, start):
    """Index of the bracket closing the one at s[start], skipping C# literals and comments."""
    stack, i = [], start
    while i < len(s):
        c = s[i]
        if c == "@" and s[i + 1:i + 2] == '"':
            i += 2
            while i < len(s):
                if s[i] == '"' and s[i + 1:i + 2] == '"':
                    i += 2
                    continue
                if s[i] == '"':
                    break
                i += 1
        elif c in "\"'":
            q, i = c, i + 1
            while i < len(s) and s[i] != q:
                i += 2 if s[i] == "\\" else 1
        elif s.startswith("/*", i):
            i = s.index("*/", i) + 1
        elif s.startswith("//", i):
            while i < len(s) and s[i] != "\n":
                i += 1
        elif c in "({[":
            stack.append(c)
        elif c in ")}]":
            o = stack.pop()
            if (c, o) not in ((")", "("), ("}", "{"), ("]", "[")):
                raise ValueError(f"mismatched {c!r} at {i}")
            if not stack:
                return i
        i += 1
    raise ValueError(f"unclosed expression at {start}")


def expressions(raw):
    """(start, end, text) of every @(...) / @{...} outside XML comments."""
    out, i = [], 0
    while i < len(raw):
        if raw.startswith("<!--", i):
            i = raw.index("-->", i) + 3
            continue
        if raw[i] == "@" and raw[i + 1:i + 2] in ("(", "{"):
            end = match_expression(raw, i + 1)
            out.append((i, end, raw[i:end + 1]))
            i = end + 1
            continue
        i += 1
    return out


def escaped(raw):
    parts, last = [], 0
    for start, end, text in expressions(raw):
        parts.append(raw[last:start])
        parts.append(text.replace("&", "&amp;").replace("<", "&lt;").replace(">", "&gt;").replace('"', "&quot;").replace("'", "&apos;"))
        last = end + 1
    parts.append(raw[last:])
    return "".join(parts)


def line_comments(expr):
    """Line comments in code, ignoring // inside string literals."""
    found, i = [], 0
    while i < len(expr):
        c = expr[i]
        if c in "\"'":
            q, i = c, i + 1
            while i < len(expr) and expr[i] != q:
                i += 2 if expr[i] == "\\" else 1
        elif expr.startswith("/*", i):
            i = expr.index("*/", i) + 1
        elif expr.startswith("//", i):
            found.append(expr[i:expr.find("\n", i)].strip())
        i += 1
    return found


def check_policy(path, is_fragment):
    raw = path.read_text(encoding="utf-8")
    rel = path.relative_to(ROOT)
    bad = sorted({hex(ord(ch)) for ch in raw if ord(ch) > 126 or (ord(ch) < 32 and ch not in "\t\n\r")})
    if bad:
        fail(f"{rel}: non-ASCII or control characters {', '.join(bad)}")
    try:
        exprs = expressions(raw)
    except ValueError as e:
        fail(f"{rel}: {e}")
        return
    for _, _, text in exprs:
        for comment in line_comments(text):
            fail(f"{rel}: line comment inside an expression, use /* */: {comment[:60]}")
    for name in set(re.findall(r"\{\{([^}]+)\}\}", raw)) - NAMED_VALUES:
        fail(f"{rel}: named value {{{{{name}}}}} is not created by deploy/main.bicep")
    try:
        root = ET.fromstring(escaped(raw))
    except ET.ParseError as e:
        fail(f"{rel}: not well-formed: {e}")
        return
    if is_fragment:
        if root.tag != "fragment":
            fail(f"{rel}: root element is <{root.tag}>, not <fragment>")
        for el in root.iter():
            if el.tag in SECTION_TAGS:
                fail(f"{rel}: <{el.tag}> is not allowed in a fragment")
        size = len(raw.encode("utf-8"))
        if size > 512 * 1024:
            fail(f"{rel}: {size} bytes is over the 512 KiB policy limit")
        if len(raw) > 131072:
            fail(f"{rel}: {len(raw)} characters is over Bicep's loadTextContent limit of 131072")
    elif root.tag != "policies":
        fail(f"{rel}: root element is <{root.tag}>, not <policies>")


def check_version():
    found = {}
    for path in FRAGMENTS.values():
        found[str(path.relative_to(ROOT))] = re.findall(r"Version (\d+\.\d+\.\d+)\.", path.read_text())
        found[str(path.relative_to(ROOT)) + " User-Agent"] = re.findall(r"reva-azure-apim/(\d+\.\d+\.\d+)", path.read_text())
    found["deploy/main.bicep"] = re.findall(r"version (\d+\.\d+\.\d+)", BICEP.read_text()) + re.findall(r"Authorization (\d+\.\d+\.\d+)", BICEP.read_text())
    found["CHANGELOG.md"] = re.findall(r"^## (\d+\.\d+\.\d+)", (ROOT / "CHANGELOG.md").read_text(), re.M)[:1]
    versions = {v for vs in found.values() for v in vs}
    if len(versions) != 1 or any(not vs for vs in found.values()):
        fail(f"versions disagree: {found}")
    return next(iter(versions)) if len(versions) == 1 else None


CREDENTIAL = [
    (re.compile(r"eyJ[A-Za-z0-9_-]{10,}\.[A-Za-z0-9_-]{10,}\.[A-Za-z0-9_-]{10,}"), "a JWT"),
    (re.compile(r"(?i)bearer\s+[A-Za-z0-9._~+/-]{24,}"), "a bearer token"),
    (re.compile(r"(?i)(secret|password|token)\s*[:=]\s*['\"][A-Za-z0-9+/_.-]{16,}['\"]"), "an inline secret"),
    (re.compile(r"-----BEGIN [A-Z ]*PRIVATE KEY-----"), "a private key"),
]


def check_credentials():
    for path in SHIPPED:
        if not path.exists():
            fail(f"{path.relative_to(ROOT)} is missing")
            continue
        text = path.read_text(encoding="utf-8")
        for rx, what in CREDENTIAL:
            if rx.search(text):
                fail(f"{path.relative_to(ROOT)}: contains what looks like {what}")


def run_tests():
    print("running the offline policy tests ...")
    r = subprocess.run(["dotnet", "run", "--project", str(ROOT / "tests/Harness")], capture_output=True, text=True)
    tail = r.stdout.strip().splitlines()[-1:] or ["(no output)"]
    print("  " + tail[0])
    if r.returncode != 0:
        fail("offline policy tests failed:\n" + "\n".join(l for l in r.stdout.splitlines() if l.startswith("FAIL")) + r.stderr[-2000:])


def main():
    for path in FRAGMENTS.values():
        check_policy(path, is_fragment=True)
    for path in EXAMPLES:
        check_policy(path, is_fragment=False)
    version = check_version()
    check_credentials()
    if "--tests" in sys.argv:
        run_tests()
    if failures:
        print("FAILED")
        for f in failures:
            print("  - " + f)
        return 1
    print(f"ok: package {version} passes every check")
    return 0


if __name__ == "__main__":
    sys.exit(main())
