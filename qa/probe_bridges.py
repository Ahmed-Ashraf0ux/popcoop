#!/usr/bin/env python3
"""Sample two PopCoop bridges into animcheck probe streams (JSONL), one file per machine.

The bridge exposes a player position (findplayer) and the current animation name
(net animstate). It does not expose yaw or a third-person skeleton, so this probe records
exactly what it has and lists the missing fields in the metadata file. The QA gate turns a
missing required field into SKIP, never into a PASS.

    python -I qa/probe_bridges.py --bridge-client <hub>/tools/bridge/bridge_client.py \
        --host-endpoint tcp://127.0.0.1:PORT --client-endpoint tcp://127.0.0.1:PORT2 \
        --seconds 20 --hz 5 --host-out host.probe.jsonl --client-out client.probe.jsonl \
        --meta probe-meta.json

Output per actor follows tools/animcheck/FORMAT.md except for the fields listed as missing:
  ref (FNV-1a of the game object name), pos (Z up, centimetres), cell (scene hash), valid3d,
  player, anim.seqs[0].group (EPlayerAnims name), dead (false: the bridge cannot read it).
"""
import argparse
import json
import re
import sys
import time
from pathlib import Path

SCALE = 100.0  # Unity metres -> probe centimetres; qa/anim-profile.json says units_per_meter 100

PLAYER_LINE = re.compile(
    r'^(?P<name>.+?) type=(?P<type>\S+) active=(?P<active>True|False) '
    r'pos=(?P<x>-?\d+(?:\.\d+)?),(?P<y>-?\d+(?:\.\d+)?),(?P<z>-?\d+(?:\.\d+)?)$')
COUNT_LINE = re.compile(r'count=(\d+)')
SCENE_LINE = re.compile(r'scene=(\S+)')
ANIM_FIELD = re.compile(r'(\w+)=([^ |]+)')
POSE_HEAD = re.compile(r'^(local|clone) yaw=(-?\d+(?:\.\d+)?) pos=')
POSE_BONE = re.compile(
    r'^(local|clone)\.bone\.(\S+)=(-?\d+(?:\.\d+)?),(-?\d+(?:\.\d+)?),(-?\d+(?:\.\d+)?)')


def fnv1a32(text):
    h = 0x811C9DC5
    for b in text.encode('utf-8', 'replace'):
        h ^= b
        h = (h * 0x01000193) & 0xFFFFFFFF
    return h


def parse_players(output):
    players = []
    scene = ''
    for raw in output.splitlines():
        m = SCENE_LINE.search(raw)
        if m and not scene:
            scene = m.group(1)
        m = PLAYER_LINE.match(raw.strip())
        if m:
            players.append({
                'name': m.group('name'),
                'active': m.group('active') == 'True',
                'x': float(m.group('x')),
                'y': float(m.group('y')),
                'z': float(m.group('z')),
                'scene': scene,
            })
    return players, scene


def parse_anim(output):
    fields = {}
    for m in ANIM_FIELD.finditer(output):
        fields[m.group(1)] = m.group(2)
    return fields


def parse_pose(output):
    """Returns {kind: {'yaw_deg': float, 'bones': {name: [x, y, z]}}} for local/clone."""
    poses = {}
    for raw in output.splitlines():
        line = raw.strip()
        m = POSE_HEAD.match(line)
        if m:
            poses[m.group(1)] = {'yaw_deg': float(m.group(2)), 'bones': {}}
            continue
        m = POSE_BONE.match(line)
        if m:
            kind = m.group(1)
            poses.setdefault(kind, {'yaw_deg': None, 'bones': {}})
            poses[kind]['bones'][m.group(2)] = [float(m.group(3)), float(m.group(4)), float(m.group(5))]
    return poses


def clean_anim(name):
    if not name:
        return None
    name = name.strip()
    if name in ('', '?', '<none>', 'None'):
        return None
    return name


def actor_from(player, group, is_player, scene, pose=None):
    actor = {
        'ref': '%08X' % fnv1a32(player['name']),
        'pos': [round(player['x'] * SCALE, 2), round(player['z'] * SCALE, 2), round(player['y'] * SCALE, 2)],
        'cell': '0x%08X' % fnv1a32(scene or player.get('scene') or 'unknown'),
        'valid3d': bool(player['active']),
        'dead': False,
        'player': bool(is_player),
        'name': player['name'],
    }
    if group:
        actor['anim'] = {'seqs': [{'slot': 0, 'group': group, 'state': 1}]}
    if pose:
        if pose.get('yaw_deg') is not None:
            actor['rot'] = [0.0, 0.0, round(float(pose['yaw_deg']) * 3.141592653589793 / 180.0, 5)]
        bones = {}
        for name, xyz in (pose.get('bones') or {}).items():
            bones[name] = [round(xyz[0] * SCALE, 2), round(xyz[2] * SCALE, 2), round(xyz[1] * SCALE, 2)]
        if bones:
            actor['bones'] = bones
    return actor


class Sampler:
    def __init__(self, bridge_client_path):
        sys.path.insert(0, str(Path(bridge_client_path).resolve().parent))
        from bridge_client import Bridge, BridgeError, CallTimeout, RpcError, WaitTimeout  # noqa: F401
        self.Bridge = Bridge
        self.errors = []

    def connect(self, endpoint):
        return self.Bridge.connect(endpoint, wait_s=5.0, timeout_s=20.0)

    def exec(self, bridge, command):
        try:
            result = bridge.exec(command, timeout_ms=15000)
            return bool(result.get('ok')), str(result.get('output') or '')
        except Exception as exc:  # noqa: BLE001 - the probe reports, the gate decides
            self.errors.append('%s: %s: %s' % (type(exc).__name__, command, exc))
            return False, ''


def main(argv=None):
    ap = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    ap.add_argument('--bridge-client', required=True)
    ap.add_argument('--host-endpoint', required=True)
    ap.add_argument('--client-endpoint', required=True)
    ap.add_argument('--seconds', type=float, default=20.0)
    ap.add_argument('--hz', type=float, default=5.0)
    ap.add_argument('--host-out', required=True)
    ap.add_argument('--client-out', required=True)
    ap.add_argument('--meta', required=True)
    a = ap.parse_args(argv)

    sampler = Sampler(a.bridge_client)
    try:
        host = sampler.connect(a.host_endpoint)
        client = sampler.connect(a.client_endpoint)
    except Exception as exc:  # noqa: BLE001
        Path(a.meta).write_text(json.dumps({'error': '%s: %s' % (type(exc).__name__, exc)}), encoding='utf-8')
        print('probe: cannot connect: %s: %s' % (type(exc).__name__, exc), file=sys.stderr)
        return 2

    period = 1.0 / max(0.5, a.hz)
    t0 = time.monotonic()
    samples = 0
    meta = {
        'missing_fields': [],
        'errors': sampler.errors,
        'samples': 0,
        'hz_requested': a.hz,
        'actor_refs': {},
        'scenes': {},
    }
    saw_rot = False
    saw_bones = False
    anim_missing = []
    refs = {'host': {}, 'client': {}}

    with open(a.host_out, 'w', encoding='utf-8') as fh, open(a.client_out, 'w', encoding='utf-8') as fc:
        while True:
            now = time.monotonic()
            if now - t0 >= a.seconds:
                break
            t_ms = round((now - t0) * 1000.0, 1)
            for machine, bridge, out in (('host', host, fh), ('client', client, fc)):
                ok_p, players_out = sampler.exec(bridge, 'findplayer')
                ok_a, anim_out = sampler.exec(bridge, 'net animstate')
                ok_pose, pose_out = sampler.exec(bridge, 'pose')
                players, scene = parse_players(players_out)
                anim = parse_anim(anim_out) if ok_a else {}
                poses = parse_pose(pose_out) if ok_pose else {}
                if not ok_p or not players:
                    continue
                local_anim = clean_anim(anim.get('localAnim'))
                clone_anim = clean_anim(anim.get('currentAnim'))
                local = [p for p in players if not p['name'].startswith('PopCoop Player')]
                clones = [p for p in players if p['name'].startswith('PopCoop Player')]
                actors = []
                for p in local[:1]:
                    actors.append(actor_from(p, local_anim, True, scene, poses.get('local')))
                    refs[machine]['local_ref'] = actors[-1]['ref']
                    refs[machine]['local_name'] = p['name']
                    if not local_anim:
                        anim_missing.append('%s local player' % machine)
                for p in clones:
                    actors.append(actor_from(p, clone_anim, False, scene, poses.get('clone')))
                    refs[machine].setdefault('clone_ref', actors[-1]['ref'])
                    refs[machine].setdefault('clone_name', p['name'])
                    if not clone_anim:
                        anim_missing.append('%s clone' % machine)
                if not actors:
                    continue
                if scene:
                    meta['scenes'][machine] = scene
                line = {'machine': machine, 't_ms': t_ms, 'actors': actors}
                out.write(json.dumps(line, separators=(',', ':')) + '\n')
                samples += 1
                if any('rot' in x for x in actors):
                    saw_rot = True
                if any('bones' in x for x in actors):
                    saw_bones = True
            pause = period - (time.monotonic() - now)
            if pause > 0:
                time.sleep(pause)

    try:
        host.close()
        client.close()
    except Exception:  # noqa: BLE001
        pass

    meta['samples'] = samples
    meta['actor_refs'] = refs
    meta['errors'] = sampler.errors
    if not saw_rot:
        meta['missing_fields'].append('rot[2] (yaw): the bridge has no player rotation command')
    if not saw_bones:
        meta['missing_fields'].append('bones (third-person skeleton): the bridge has no bone command')
    if anim_missing:
        meta['missing_fields'].append('anim.seqs[0].group for: ' + ', '.join(sorted(set(anim_missing))))
    elapsed = max(0.001, time.monotonic() - t0)
    meta['hz_actual'] = round(samples / 2.0 / elapsed, 2)
    Path(a.meta).write_text(json.dumps(meta, indent=2), encoding='utf-8')
    print('probe: %d probe lines, %.1f Hz per machine, errors=%d, missing=%s'
          % (samples, meta['hz_actual'], len(sampler.errors), '; '.join(meta['missing_fields']) or 'none'))
    return 0 if samples > 0 else 1


if __name__ == '__main__':
    raise SystemExit(main())
