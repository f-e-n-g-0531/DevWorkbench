"""Report rustfmt locations and line layouts without copying source into annotations."""

from pathlib import Path
import re
import sys


def layouts(log):
    root = Path('src-tauri').resolve()
    include = False
    for line in log:
        if line.startswith('Diff in '):
            include = False
            match = re.fullmatch(r'Diff in (.+\.rs):([0-9]+):\s*', line)
            if not match:
                continue
            path = Path(match[1]).resolve()
            if not path.is_relative_to(root):
                continue
            name = path.relative_to(root).as_posix()
            if re.fullmatch(r'[A-Za-z0-9_./-]{1,240}', name):
                include = True
                yield f'{name}:{match[2]}'
        elif include and line.startswith(('+', '-')):
            # Keep indentation and structural punctuation; replace all other runs
            # (including identifiers and literal contents) with their lengths.
            text = line[1:].lstrip(' ')
            indent = len(line) - 1 - len(text)
            shape = re.sub(r'[^ ()\[\]{},.;:?=<>!&|]+', lambda m: str(len(m[0])), text)
            yield f'{line[0]}{indent} {shape[:240]}'


def annotate(lines):
    # Only the separator contributes workflow command escapes. Keep each message
    # below the annotation size limit and reserve the last slot for truncation.
    chunk = ''
    count = 0
    for line in lines:
        if len(chunk) + len(line) + 3 > 3500:
            print(f'::warning::rustfmt layout%0A{chunk}')
            count += 1
            if count == 9:
                print('::warning::Further rustfmt changes omitted; see the formatting log.')
                return
            chunk = ''
        chunk += line + '%0A'
    if chunk:
        print(f'::warning::rustfmt layout%0A{chunk}')


if __name__ == '__main__':
    with Path(sys.argv[1]).open(encoding='utf-8') as log:
        annotate(layouts(line.rstrip('\n') for line in log))
