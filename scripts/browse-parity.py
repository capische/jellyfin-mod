#!/usr/bin/env python3
"""Browse parity through a real Jellyfin host (TVR15, review 2026-12-12).

The browse grid's native rows come from one batch DTO call (`BrowseController`, TVR15) where a call per row built
them before. This script proves, against a running server, that a user sees the same grid from both builds: it
signs in as the user, asks `POST /JellyfinMod/Browse` a fixed set of questions for every Movies and Shows library
the user can see, and saves the answers; `compare` then checks two captures (one per plugin build, same server
state) row by row. Nothing is mocked: the host applies the user's library access, parental rating, blocked tags
and blocked unrated items itself.

    browse-parity.py capture --url http://127.0.0.1:8096 --user NAME --out DIR [--touch-series NAME]
    browse-parity.py compare DIR_A DIR_B

`capture` signs in with an empty password (the isolated environments' accounts have none) and never prints or
stores the token. It refuses any address that is not this machine's loopback, so it cannot reach production.
`--touch-series NAME` also covers "right after a save": it toggles that series' favourite, captures the Shows
grids at once (the host's user-data cache then holds the row just written), and toggles it back.

`compare` exits 1 on any difference in the ordered ids, the totals, or a row's user data (played, played
percentage, unplayed count, favourite), child and recursive counts or media source count, and prints each.
It also says whether the saved answers are byte-identical. Run both captures on the same data: stop the
environment, swap only the plugin assembly, start it, capture again.

One difference is known and accepted (review 2026-12-12, P3-8; measured on Jellyfin 12.4): after a save, a
series row's `UserData.Key` can differ, for as long as the host keeps that row in its user-data cache (it was
still so two minutes later, with the favourite set back; a restart clears it). The host's batch DTO path reads
that cache, which holds the key the save wrote last (the item's id form), where the per-row path returned the
first of the item's keys (its provider id). Played state, counts and favourite are the same row's and match; no
client of the grid reads the key. `compare` prints these as KNOWN and does not count them.
"""
import argparse
import hashlib
import json
import pathlib
import sys
import urllib.parse
import urllib.request

CLIENT = 'MediaBrowser Client="browse-parity", Device="cli", DeviceId="browse-parity-cli", Version="1.0"'
LOOPBACK = {'127.0.0.1', 'localhost', '::1'}
# The same questions the web's grid asks: sorts, pages and the played, unplayed and favourite filters.
QUESTIONS = [
    ('name', {'sortBy': ['SortName'], 'sortOrder': 'Ascending', 'startIndex': 0, 'limit': 100, 'filters': {}}),
    ('dateplayed', {'sortBy': ['DatePlayed', 'SortName'], 'sortOrder': 'Descending', 'startIndex': 0, 'limit': 100, 'filters': {}}),
    ('page2', {'sortBy': ['SortName'], 'sortOrder': 'Ascending', 'startIndex': 2, 'limit': 3, 'filters': {}}),
    ('played', {'sortBy': ['SortName'], 'sortOrder': 'Ascending', 'startIndex': 0, 'limit': 100, 'filters': {'status': ['IsPlayed']}}),
    ('unplayed', {'sortBy': ['SortName'], 'sortOrder': 'Ascending', 'startIndex': 0, 'limit': 100, 'filters': {'status': ['IsUnplayed']}}),
    ('favorite', {'sortBy': ['SortName'], 'sortOrder': 'Ascending', 'startIndex': 0, 'limit': 100, 'filters': {'status': ['IsFavorite']}}),
]
SERIES_ONLY = [('seriesdate', {'sortBy': ['SeriesDatePlayed', 'SortName'], 'sortOrder': 'Descending', 'startIndex': 0, 'limit': 100, 'filters': {}})]
USER_DATA = ['Played', 'PlayedPercentage', 'UnplayedItemCount', 'IsFavorite', 'PlaybackPositionTicks', 'PlayCount', 'LastPlayedDate', 'Key']
ITEM = ['Id', 'Name', 'Type', 'ChildCount', 'RecursiveItemCount', 'MediaSourceCount']
KNOWN = {'UserData.Key'}


class Host:
    def __init__(self, url):
        parsed = urllib.parse.urlparse(url)
        if parsed.scheme != 'http' or parsed.hostname not in LOOPBACK:
            sys.exit('browse-parity only talks to an isolated environment on this machine (http://127.0.0.1:<port>)')
        self.url = url.rstrip('/')
        self.header = 'Authorization', CLIENT
        self.user_id = ''

    def call(self, method, path, body=None):
        data = None if body is None else json.dumps(body).encode()
        request = urllib.request.Request(self.url + path, data=data, method=method)
        request.add_header(*self.header)
        if data is not None:
            request.add_header('Content-Type', 'application/json')
        with urllib.request.urlopen(request, timeout=60) as response:
            return response.read()

    def sign_in(self, user):
        answer = json.loads(self.call('POST', '/Users/AuthenticateByName', {'Username': user, 'Pw': ''}))
        self.header = 'Authorization', CLIENT + ', Token="%s"' % answer['AccessToken']
        self.user_id = answer['User']['Id']


def capture(arguments):
    host = Host(arguments.url)
    host.sign_in(arguments.user)
    out = pathlib.Path(arguments.out)
    out.mkdir(parents=True, exist_ok=True)
    views = json.loads(host.call('GET', '/UserViews?userId=' + host.user_id)).get('Items', [])
    libraries = [(view['Name'], view['Id'], {'movies': 'movie', 'tvshows': 'series'}[view['CollectionType']])
                 for view in views if view.get('CollectionType') in ('movies', 'tvshows')]
    # An empty list is an answer too (a user with no library): compare then sees the same nothing from both builds.
    (out / 'libraries.json').write_text(json.dumps([[name, kind] for name, _, kind in libraries], indent=1))

    def ask(suffix=''):
        for name, library, kind in libraries:
            for label, question in QUESTIONS + (SERIES_ONLY if kind == 'series' else []):
                body = {'mediaType': kind, 'targetLibraryId': library, 'randomSeed': '0', **question}
                answer = host.call('POST', '/JellyfinMod/Browse', body)
                (out / f'{kind}-{name}-{label}{suffix}.json'.replace(' ', '_')).write_bytes(answer)
                print(f'{arguments.user}: {kind} {name} {label}{suffix}: {json.loads(answer)["totalRecordCount"]} rows in all')

    ask()
    if arguments.touch_series:
        found = json.loads(host.call('GET', '/Items?' + urllib.parse.urlencode({
            'userId': host.user_id, 'recursive': 'true', 'includeItemTypes': 'Series', 'searchTerm': arguments.touch_series, 'limit': 1}))).get('Items', [])
        if not found:
            sys.exit(f'--touch-series: {arguments.user} sees no series named {arguments.touch_series}')
        path = f'/UserFavoriteItems/{found[0]["Id"]}?userId={host.user_id}'
        was = bool(found[0].get('UserData', {}).get('IsFavorite'))
        host.call('DELETE' if was else 'POST', path)
        try:
            ask('-aftersave')
        finally:
            host.call('POST' if was else 'DELETE', path)


def rows_of(path):
    answer = json.loads(path.read_bytes())
    rows = []
    for row in answer.get('items', []):
        item = row.get('nativeItem') or {}
        entry = row.get('entry') or {}
        user_data = item.get('UserData') or {}
        rows.append({'kind': row.get('kind'), 'entry': entry.get('id') or entry.get('tmdbId'), **{key: item.get(key) for key in ITEM},
                     **{'UserData.' + key: user_data.get(key) for key in USER_DATA}})
    return answer.get('totalRecordCount'), rows


def compare(arguments):
    first, second = pathlib.Path(arguments.a), pathlib.Path(arguments.b)
    names = sorted({path.name for path in first.glob('*.json')} | {path.name for path in second.glob('*.json')})
    differences = identical = known = 0
    for name in names:
        a, b = first / name, second / name
        if not a.exists() or not b.exists():
            differences += 1
            print(f'DIFF {name}: only in {"A" if a.exists() else "B"}')
            continue
        if hashlib.sha256(a.read_bytes()).digest() == hashlib.sha256(b.read_bytes()).digest():
            identical += 1
            continue
        if name == 'libraries.json':
            differences += 1
            print('DIFF libraries.json: the user sees different libraries')
            continue
        (total_a, rows_a), (total_b, rows_b) = rows_of(a), rows_of(b)
        found = []
        if total_a != total_b:
            found.append(f'total {total_a} != {total_b}')
        if [row['Id'] or row['entry'] for row in rows_a] != [row['Id'] or row['entry'] for row in rows_b]:
            found.append('ordered ids differ')
        else:
            for row_a, row_b in zip(rows_a, rows_b):
                for key in row_a:
                    if row_a[key] == row_b[key]:
                        continue
                    line = f'{row_a["Name"] or row_a["entry"]}: {key} {row_a[key]!r} != {row_b[key]!r}'
                    if key in KNOWN:
                        known += 1
                        print(f'KNOWN {name}: {line}')
                    else:
                        found.append(line)
        differences += len(found)
        for line in found:
            print(f'DIFF {name}: {line}')
    print(f'{len(names)} answers, {identical} byte-identical, {differences} difference(s) in ids, totals, user data or counts, '
          f'{known} known user-data key difference(s)')
    return 1 if differences else 0


def main():
    parser = argparse.ArgumentParser(description=__doc__.split('\n')[0])
    commands = parser.add_subparsers(dest='command', required=True)
    take = commands.add_parser('capture')
    take.add_argument('--url', required=True)
    take.add_argument('--user', required=True)
    take.add_argument('--out', required=True)
    take.add_argument('--touch-series')
    take.set_defaults(run=capture)
    diff = commands.add_parser('compare')
    diff.add_argument('a')
    diff.add_argument('b')
    diff.set_defaults(run=compare)
    arguments = parser.parse_args()
    sys.exit(arguments.run(arguments) or 0)


if __name__ == '__main__':
    main()
