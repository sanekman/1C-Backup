"""Two independent Windows installations, private Ethernet, no forwarded ports."""
import json
import os
from pathlib import Path
import secrets
import shutil
import socket
import subprocess
import tempfile
import time
import zipfile

from run import VM, ISO_URL, HERE, answer, download, guest_channel, sha256


def provision(root, name, password, token, service, media, files):
    root.mkdir()
    seed = root / 'seed'
    seed.mkdir()
    (seed / 'SPBLAB.marker').touch()
    (seed / 'owner.secret').write_text(password)
    (seed / 'control.secret').write_text(token)
    (seed / 'service.secret').write_text(service)
    # Server Core keeps two independent system disks within the hosted runner's space.
    xml = answer(password).replace('SPB-VM', name).replace('<Value>2</Value>', '<Value>1</Value>')
    (seed / 'Autounattend.xml').write_text(xml)
    for script in ('bootstrap.ps1', 'owner-task.ps1', 'control-agent.ps1'):
        shutil.copyfile(HERE / script, seed / script)
    shutil.copyfile(media / 'vc.exe', seed / 'vc_redist.x64.exe')
    with zipfile.ZipFile(seed / 'bundle.zip', 'x', zipfile.ZIP_DEFLATED, compresslevel=1) as archive:
        archive.write(HERE / 'remote-sql.ps1', 'remote-sql.ps1')
        for file in files:
            archive.write(file, file.relative_to(media))
    subprocess.run(['genisoimage', '-quiet', '-J', '-R', '-V', 'SPBLAB', '-o', str(root / 'seed.iso'), str(seed)], check=True)
    return VM(root, media / 'windows.iso', root / 'seed.iso')


def task(ps, phase, timeout, on_poll=None):
    print('Windows phase:', phase, flush=True)
    ps(f"$a=New-ScheduledTaskAction -Execute 'powershell.exe' -Argument '-NoProfile -ExecutionPolicy Bypass -File C:\\SPBLab\\bundle\\remote-sql.ps1 -Phase {phase}';"
       f"Register-ScheduledTask -TaskName 'SQL-{phase}' -Action $a -User Administrator -Password (Get-Content C:\\SPBLab\\owner.secret -Raw) -RunLevel Highest | Out-Null;"
       f"Start-ScheduledTask -TaskName 'SQL-{phase}'")
    deadline = time.monotonic() + timeout
    while time.monotonic() < deadline:
        time.sleep(5)
        raw = ps(f"if(Test-Path C:\\SPBLab\\{phase}.json){{Get-Content C:\\SPBLab\\{phase}.json -Raw}}"
                 f"elseif((Get-ScheduledTask 'SQL-{phase}').State -eq 'Ready'){{throw 'Owner task exited without report'}}")
        if not raw and on_poll is not None:
            on_poll()
        if raw:
            result = json.loads(raw)
            print(result, flush=True)
            if not result['success'] or result['phase'] != phase:
                raise RuntimeError('Failed Windows phase: ' + phase)
            return result
    raise TimeoutError(phase)


def exercise_outage(sql, agent, report):
    # Signal only the expected transition, never execute guest-provided commands.
    pending = [('offline', 'Stopped'), ('online', 'Running')]

    def advance():
        if not pending:
            return
        phase, expected = pending[0]
        marker = rf'C:\SPBLab\results\{phase}'
        if agent(f"Test-Path -LiteralPath '{marker}.request'") != 'True':
            return
        report[phase] = task(sql, phase, 165)
        if report[phase]['sqlState'] != expected:
            raise RuntimeError('Unexpected SQL service state during ' + phase)
        agent(f"New-Item -ItemType File -Path '{marker}.ready' | Out-Null")
        pending.pop(0)

    result = report['agent'] = task(agent, 'agent', 1900, advance)
    runs = (result['baseline'], result['failed'], result['run'])
    if pending or not all(runs) or len(set(runs)) != 3 or result['firstHash'] == result['sha256']:
        raise RuntimeError('Missing independent baseline, outage or recovery evidence')


def main():
    media = Path('artifacts/pair').resolve()
    report = {'revision': os.environ['GITHUB_SHA'], 'success': False}
    if (media / 'revision').read_text(encoding='utf-8-sig').strip() != report['revision']:
        raise RuntimeError('Unrelated Windows probe')
    report['sql_sha256'] = sha256(media / 'express.exe')
    # Bound slow transfers as well as stalled sockets on disposable runners.
    print('Downloading Windows Server Evaluation', flush=True)
    subprocess.run(['curl', '--fail', '--silent', '--show-error', '--location', '--proto', '=https',
                    '--speed-limit', '2097152', '--speed-time', '45', '--max-time', '480',
                    '--retry', '3', '--retry-all-errors', '--retry-max-time', '600',
                    '--output', str(media / 'windows.iso'), ISO_URL], check=True, timeout=1100)
    print('Downloaded bytes:', (media / 'windows.iso').stat().st_size, flush=True)
    if (media / 'windows.iso').stat().st_size < 4 * 1024**3:
        raise RuntimeError('Incomplete Windows ISO')
    report['iso_sha256'] = sha256(media / 'windows.iso')
    download('https://aka.ms/vs/17/release/vc_redist.x64.exe', media / 'vc.exe')
    service = 'SpB!9-' + secrets.token_urlsafe(24)
    print('::add-mask::' + service)
    with tempfile.TemporaryDirectory() as tmp:
        links = socket.socketpair()
        vms = []
        guests = []
        try:
            for i, name in enumerate(('SPB-SQL', 'SPB-AGENT')):
                password = 'SpB!9-' + secrets.token_urlsafe(24)
                token = secrets.token_urlsafe(32)
                print('::add-mask::' + password)
                print('::add-mask::' + token)
                files = [media / 'express.exe'] if i == 0 else [
                    f for part in ('agent', 'probe') for f in (media / part).rglob('*') if f.is_file()]
                vm = provision(Path(tmp) / name, name, password, token, service, media, files)
                vms.append(vm)
                guests.append(guest_channel(vm, password, token, {}))
            for i, vm in enumerate(vms):
                vm.start(install=True, link=links[i], node=i+1)
                links[i].close()
            # Send keys to both guests while firmware initializes. The boot
            # prompt can appear late when two guests compete for CPU.
            time.sleep(1)
            for _ in range(60):
                for vm in vms:
                    vm.command('send-key', {'keys': [{'type': 'qcode', 'data': 'ret'}]})
                time.sleep(0.7)
            for vm, (_, ready) in zip(vms, guests):
                try:
                    ready(2100)
                except Exception:
                    print(vm.root.name, vm.process.poll(), (vm.root / 'qemu.log').read_text(errors='replace')[-500:])
                    raise
                vm.command('eject', {'device': 'seed', 'force': True})
            sql, agent = (guest[0] for guest in guests)
            report['setup'] = task(sql, 'setup', 1800)
            cert = sql(r"[Convert]::ToBase64String([IO.File]::ReadAllBytes('C:\SPBLab\server.cer'))")
            agent(r"[IO.File]::WriteAllBytes('C:\SPBLab\server.cer',[Convert]::FromBase64String('" + cert + "'))")
            exercise_outage(sql, agent, report)
            report['restore'] = task(sql, 'restore', 240)
            if not (report['agent']['run'] and len(report['agent']['sha256']) == 64
                    and report['agent']['sha256'] == report['restore']['sha256'] and report['restore']['rows'] == 1):
                raise RuntimeError('The delivered and restored BAK differ')
            report['success'] = True
        finally:
            for vm in vms:
                vm.stop()
            for link in links:
                link.close()
            Path('artifacts/sql-pair.json').write_text(json.dumps(report, indent=2))


if __name__ == '__main__':
    main()
