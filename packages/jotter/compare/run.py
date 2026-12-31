#!/usr/bin/env python3
"""Asks Newtonsoft.Json and Jotter the same questions and lists where the answers differ.

    python3 packages/jotter/compare/run.py [--count 20000] [--seed 1] [--show 20]

Needs the .NET 10 SDK, and nuget.org the first time. The questions are written by hand
and then changed at random. Differences that are meant are listed in MEANT, with why.
"""
import argparse, json, os, pathlib, random, re, subprocess, sys, tempfile

HERE = pathlib.Path(__file__).resolve().parent
ROOT = HERE.parents[2]

TEXTS = [
    '{}', '[]', 'null', 'true', '1', '-0', '-0.0', '1.0', '1e3', '1E-7', '123456789012345678901234567890', '9223372036854775807',
    '9223372036854775808', '-9223372036854775808', '0x1F', '017', '.5', '5.', '+1', '-', '1.5e', '00', '08', 'NaN', 'Infinity', '-Infinity',
    'undefined', '"a"', "'a'", "'it\\'s'", '"\\u00e9\\ud83d\\ude00\\n\\t\\/\\b\\f"', '"\\x"', '"\\u12"', '"abc', "{a:1,'b':2,\"c\":3}",
    '{"a":1,}', '[1,2,]', '[1,,2]', '[,]', '{"a":1,"a":2}', '{"a"}', '{"a":}', '{"a" 1}', '{a b:1}', '[1 2]', '[1}', '{"a":1]', '[1', '{"a":{"b":[1,{"c":null}]}}',
    '/* c */ [1, /* d */ 2] // end', '[1]//', '[/]', '[1] 2', '[1],', '1 1', '', ' ', '\n\n{\n  "a": tru\n}', 'nul', 'nullx', 'truefalse',
    '{"date":"2012-04-23T18:25:43.511Z","n":-1.25,"big":1.7976931348623157E+308,"tiny":5E-324,"third":0.3333333333333333}',
    '{"$id":"1","a b":{"c.d":[1,2,3]},"e\'f":true,"":0}', '[[1,2],[3,[4]],[]]', '"\t"', '"a\nb"', '1e400', '-1e400', '1e-400', '[1.10, 100.0, 1e15, 1e16, 1e-5, 0.0001, 123456789.125]',
    '{"a":"\\u2028<>&\'\\u0085\\u007f"}', '{$a:1,_b:2,c1:3,"d":4}', '{1:2}', '{"a":\'x\', b : "y" }',
]
STORE = json.dumps({"store": {"book": [
    {"category": "reference", "author": "Nigel Rees", "title": "Sayings", "price": 8.95},
    {"category": "fiction", "author": "Evelyn Waugh", "title": "Sword", "price": 12.99, "tags": ["war", 1]},
    {"category": "fiction", "title": "Moby Dick", "isbn": "0-553", "price": 8.99, "ok": True},
    {"category": "fiction", "title": "Rings", "isbn": "0-395", "price": 22, "ok": None}],
    "bicycle": {"color": "red", "price": 19.95}}, "limit": 10, "a b": {"c'd": [0, 1, 2, 3, 4, 5]}, "n": [[1, 2], [3, 4]]})
PATHS = [
    '', '$', 'store', '$.store.book[0].title', '$.store.book[*].author', '$..price', '$..*', '$.store.*', '$..book[2]', '$..book[-1:]', '$..book[0,1]',
    '$..book[:2]', "$['a b']['c\\'d'][1:5:2]", "$['a b']..[::-1]", "$['a b'].*[4:1:-1]", '$..book[?(@.isbn)]', '$..book[?(@.price < 10)]', '$..book[?(@.price < $.limit)]',
    "$..book[?(@.category == 'fiction' && @.price > 10)]", "$..book[?(@.category == 'reference' || @.price > 20)].title", "$..book[?(@.title =~ /^s.*S$/i)].title",
    '$..book[?(@.ok == true)]', '$..book[?(@.ok == null)]', '$..book[?(@.ok != null)].title', "$..book[?(@.price === 22)]", "$..book[?(@.price !== 22)].price", '$.n[*][0]', '$.n[0][5]', '$.n[5]',
    '$.nothing', '$.store.nothing.more', "$.store['book','bicycle']", '$[0]', '$.n.x', '$..[?(@.color)]', "$.store.book[?(@.tags[0] == 'war')].title", '$.n[?(@[0] > 1)]',
    '$.', '$..', '$[', '$[]', '$.store[', "$['a", '$[a]', '$[1', '$[1:2:0]', '$[::]', '$.store.book[?(', '$.store.book[?(@.a', '$.store.book[?(@.a == )]', "$.x[?(@.a == 'b)]", 'a..b', '[0] a', '$. a', 'store .book', "$.store.book[?(@.price<>8.95)].title", '$..book.length', '$[?(@.a = 1)]', '[1,]', '[1.5]', '*', '$*', 'n[*].*', "$..book[?(@.price > '9')].price", "$..book[?(!@.isbn)]", '$..book[(@.length-1)]', '$.n[1:]', '$.n[:-1]', '$.n[-5:9]',
]
MERGES = [
    ('{"a":1}', '{"b":2}'), ('{"a":{"x":1,"y":[1]}}', '{"a":{"y":[2,1],"z":null}}'), ('{"a":1}', '{"a":null}'), ('{"a":1}', '{"a":{"b":1}}'), ('{"a":{"b":1}}', '{"a":3}'),
    ('[1,2,3]', '[3,4]'), ('[{"a":1},2]', '[{"b":2},null,5]'), ('{"a":[1]}', '{"a":2}'), ('{"a":[{"x":1}]}', '{"a":[{"x":1},{"x":2}]}'), ('{}', '{"A":1,"a":2}'), ('{"a":null}', '{"a":[1]}'), ('[1.0,"1"]', '[1,"1",true]'),
]
THINGS = [
    '{"Id":1,"Name":"x"}', '{"id":1,"NAME":"x","note":null,"active":true,"ratio":2,"total":1.10,"parts":[{"Name":"p","Count":3,"Price":1.5},{}],"sizes":{"a":1,"b":-2},"codes":[1,2],"kind":"Big","maybe":4}',
    '{"Id":"12","Name":5,"Active":"true","Ratio":"1.5","Total":"3.0","Codes":["1"],"Kind":1,"Maybe":null}', '{"Id":1.0,"Name":"x"}', '{"Id":1.5,"Name":"x"}', '{"Id":1,"Name":true}', '{"Id":1,"Name":"x","Active":1}', '{"Id":1,"Name":"x","Active":"yes"}',
    '{"Id":99999999999,"Name":"x"}', '{"Id":1,"Name":"x","Unknown":{"a":[1,{"b":2}]},"Kind":"big"}', '{"Id":1,"Name":"x","Kind":"Huge"}', '{"Id":1,"Name":"x","Parts":{}}', '{"Id":1,"Name":"x","Sizes":[]}', '{"Id":1,"Name":"x","Ratio":null}', '{"Name":"x"}', '{"Id":1}', '{"Id":1,"Name":null}', '[]', '3', "{Id:1,Name:'x',Ratio:NaN}", '{"Id":1,"Name":"x","Ratio":1e400}', '{"Id":1,"Name":"x","Total":1e2}', '{"Id":1,"Name":"x","Total":0.10000000000000000001}', '{"Id":1,"Name":{"a":1}}', '{"Id":1,"Name":"x","Id":2}', '{"Id":1,"Name":"x","Parts":[1]}', '{"Id":1,"Name":"x","Codes":3}', '{"Id":"","Name":"x"}', '{"Id":" 7 ","Name":"x","Maybe":""}', '{"Id":1,"Name":"x","Ratio":100,"Sizes":{"é\\n":1}}',
]
NAMES = ['URLValue', 'URL', 'ID', 'I', '', 'Person', 'iPhone', 'IPhone', 'I Phone', 'I  Phone', ' IPhone', ' IPhone ', 'IsCIA', 'VmQ', 'Xml2Json', 'SnAkEcAsE', 'SnA__kEcAsE', 'already_snake_case_', 'IsJSONProperty', 'SHOUTING_CASE', '9999-12-31T23:59:59.9999999Z', 'Hi!! This is text. Time to test.', 'BUILDING', 'BUILDING Property', 'Building Property', 'BUILDING PROPERTY', 'aB1C', 'A1', 'ÉtatCivil']
BITS = list('{}[]:,"\'/*\\ \n\t0123456789.-+eEaxtfnuN') + ['null', 'true', '//', '/*', '*/', '\\u', '1e', '""', '\r\n', 'é']
PATH_BITS = list('$.[]*?()@:,\'"-0123 ab=!<>&|/~') + ['..', '[*]', '[0]', '==', '&&', '||', '[?(', ')]', '.book', '.price']


def changed(r, text, bits):
    for _ in range(r.choice((1, 1, 1, 2, 3))):
        i = r.randrange(len(text) + 1)
        k = r.random()
        if k < .4: text = text[:i] + r.choice(bits) + text[i:]
        elif k < .7: text = text[:i] + text[i + 1:]
        elif k < .9: text = text[:i] + r.choice(bits) + text[i + 1:]
        else: text = text[:i]
    return text


def cases(count, seed):
    r = random.Random(seed)
    out = []
    for t in TEXTS: out += [[k, t] for k in ('parse', 'indented', 'tokens', 'typed')] + [['html', t], ['ascii', t]]
    out += [[k, STORE, p] for p in PATHS for k in ('path', 'strict')]
    out += [[k, a, b] for a, b in MERGES for k in ('merge', 'union', 'overlay', 'equal')]
    out += [['typed', t] for t in THINGS] + [['tokens', t] for t in THINGS] + [['names', n] for n in NAMES]
    out += [['equal', a, b] for a in TEXTS[:20] for b in TEXTS[:20]]
    while len(out) < count:
        k = r.random()
        if k < .3: out.append(['parse', changed(r, r.choice(TEXTS + THINGS), BITS)])
        elif k < .55: out.append(['tokens', changed(r, r.choice(TEXTS + THINGS), BITS)])
        elif k < .75: out.append(['typed', changed(r, r.choice(THINGS), BITS)])
        elif k < .95: out.append([r.choice(('path', 'strict')), STORE, changed(r, r.choice(PATHS), PATH_BITS)])
        else: out.append(['names', changed(r, r.choice(NAMES), list('aBC _-1é'))])
    return out


NAMES_OF_TYPES = {'System.Int32[]': 'a list', 'System.Collections.Generic.List`1[Part]': 'a list', 'System.Collections.Generic.Dictionary`2[System.String,System.Int64]': 'a dictionary',
                  'System.Nullable`1[System.Int32]': 'int', 'System.Nullable`1[System.Double]': 'double', 'System.Int32': 'int', 'System.Int64': 'long', 'System.Double': 'double', 'System.Decimal': 'decimal', 'System.Boolean': 'bool'}


def shape(message):
    return re.sub(r"Path '.*", '', message)


def meant(case, theirs, ours):
    """Why two answers may differ, or None."""
    kind, text = case[0], case[1]
    errors = theirs.startswith('!') and ours.startswith('!')
    if theirs.startswith('!!'): return 'the original fails with another exception, such as IndexOutOfRangeException'
    if kind == 'strict' and re.fullmatch(r"! Property '.*' does not exist on JObject\.", theirs) and ',' in case[2]:
        return 'several names in one step: the original fails even when they exist'
    if 'Bad regular expression' in ours: return 'a regular expression that .NET takes only when it is used'
    if ours.endswith('.') and 'while parsing comment' in ours and text.endswith('/'): return 'a slash after everything: the original stops before it'
    if errors and kind in ('path', 'strict'): return 'a path that cannot be read: another message'
    if kind in ('path', 'strict') and ours.startswith('! Unexpected character while parsing path'): return 'something after a complete part of a path: the original skips it'
    if errors and "Path '', line 0, position 0." in ours and kind == 'parse' and text.startswith('//'): return 'nothing but a comment: line 0'
    if '\r\n' in text and re.sub('line \\d+', '', theirs) == re.sub('line \\d+', '', ours): return 'a carriage return and a line feed at the end: one line, not two'
    if text.startswith('//') and ', line 0' in ours: return 'nothing but a comment: line 0'
    if theirs.rpartition(', line ')[0] == ours.rpartition(', line ')[0] != '' and ('nterminated' in ours or 'escape sequence' in ours or 'parsing comment' in ours): return 'line and position where the text ends inside quotes or a comment'
    if 'end while parsing Unicode' in theirs and 'Unterminated' in ours: return 'text without its closing quote, after a Unicode escape: another message'
    if theirs.replace('\0', 'the end') == ours: return 'the end where a colon is needed: the original shows a zero character'
    if kind != 'typed': return None
    if errors and 'Unexpected character' in ours and shape(theirs) == shape(ours): return 'position of an unexpected character where a type is read: the original counts it'
    if 'Unexpected character' in theirs and ':,' in text: return 'a missing value that is replaced later: accepted'
    for a, b in NAMES_OF_TYPES.items(): theirs = theirs.replace(f"'{a}'", f"'{b}'")
    theirs = re.sub(r" because the type requires .*(?= Path ')", '.', theirs)
    if theirs == ours: return 'names of types, and no advice about attributes'
    if theirs == 'null': return 'no value: an error, because the type is not optional'
    if errors and 'expects a value but got null' in theirs and '{null}' in ours: return 'null where a value is required: the error is at the member'
    if ours.startswith("! Error converting value {null} to type 'int'. Path 'Maybe'"): return 'empty text for a member that may be null: not taken as null'
    if not ours.startswith('!') and len(re.findall(r'"?id"?:', text, re.I)) > 1: return 'a wrong value that the same name replaces later: accepted'
    if 'not a valid decimal' in theirs and ':.' in text: return 'a decimal that starts with a point: accepted'
    if 'parsing value: t' in theirs or 'parsing value: f' in theirs: return 'true as a number: 1, also where the member may be null'
    if errors and shape(theirs) != shape(ours): return 'two mistakes in one document: the other one is reported'
    return None


def main():
    p = argparse.ArgumentParser()
    p.add_argument('--count', type=int, default=20000)
    p.add_argument('--seed', type=int, default=1)
    p.add_argument('--show', type=int, default=20)
    p.add_argument('--meant', type=int, default=0, help='examples of each difference that is meant')
    a = p.parse_args()
    out = ROOT / 'out' / 'jotter'
    out.mkdir(parents=True, exist_ok=True)
    bsharp = os.environ.get('BSHARP', str(ROOT / 'bsharp'))
    builds = [subprocess.Popen(['dotnet', 'build', '-c', 'Release', '-v', 'q', '-nologo', '-o', str(out / 'original'), str(HERE / 'original')], stdout=subprocess.PIPE, text=True),
              subprocess.Popen([bsharp, 'build', '--release', '-o', str(out / 'ours')], cwd=HERE / 'ours', stdout=subprocess.PIPE, stderr=subprocess.STDOUT, text=True)]
    for b in builds:
        text = b.communicate()[0]
        if b.returncode: sys.exit(text)
    questions = cases(a.count, a.seed)
    (out / 'cases').write_text('\n'.join(map(json.dumps, questions)) + '\n')
    subprocess.run([out / 'original' / 'original', out / 'cases', out / 'original.txt'], check=True)
    subprocess.run([out / 'ours', out / 'cases', out / 'ours.txt'], check=True)
    theirs, ours = ((out / f).read_text().split('\n')[:-1] for f in ('original.txt', 'ours.txt'))
    if not len(theirs) == len(ours) == len(questions): sys.exit(f'{len(questions)} questions, {len(theirs)} and {len(ours)} answers')
    known, bad = {}, []
    for q, t, o in zip(questions, theirs, ours):
        if t == o: continue
        why = meant(q, t, o)
        if why: known.setdefault(why, []).append((q, t, o))
        else: bad.append((q, t, o))
    seen = {}
    for q, t, o in bad: seen.setdefault((q[0], re.sub(r'[0-9]+|\'.*?\'', '', t)[:60], re.sub(r'[0-9]+|\'.*?\'', '', o)[:60]), (q, t, o))
    for q, t, o in list(seen.values())[:a.show]: print(f'{q[0]:9}{q[-1]!r}\n  original {t[:600]}\n  jotter   {o[:600]}')
    for why, n in sorted(known.items()): 
        print(f'{len(n):7} meant: {why}')
        for q, t, o in random.Random(a.seed).sample(n, min(a.meant, len(n))): print(f'          {q[-1]!r}\n            {t[:300]}\n            {o[:300]}')
    print(f'{len(questions)} questions, {len(questions) - len(bad) - sum(map(len, known.values()))} same, {sum(map(len, known.values()))} meant, {len(bad)} different')
    sys.exit(1 if bad else 0)


main()
