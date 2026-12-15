"""Fail closed before publishing APKs from this exact source version and signing key."""
from pathlib import Path
import hashlib
import json
import os
import re
import subprocess
import zipfile


def output(*args):
    return subprocess.check_output(args, text=True, stderr=subprocess.STDOUT)


version, build = re.search(r'^version:\s*(\d+\.\d+\.\d+)\+(\d+)\s*$',
                           Path('pubspec.yaml').read_text(), re.M).groups()
fingerprint = os.environ['ANDROID_SIGNING_CERT_SHA256'].lower()
if not re.fullmatch(r'[0-9a-f]{64}', fingerprint):
    raise ValueError('Configure the expected release signing certificate SHA256')
tools = Path(os.environ['ANDROID_HOME']) / 'build-tools/36.0.0'
distribution = Path('test/distribution')
abis = {'armeabi-v7a': 1, 'arm64-v8a': 2, 'x86_64': 4}
expected = set()
results = []
for abi, offset in abis.items():
    name = f'HentaiPark-{version}-{build}-android-{abi}.apk'
    apk = distribution / name
    digest = hashlib.sha256(apk.read_bytes()).hexdigest()
    if (distribution / (name + '.sha256')).read_text().strip() != f'{digest}  {name}':
        raise ValueError(f'APK checksum mismatch: {name}')
    verification = output(str(tools / 'apksigner'), 'verify', '--verbose', '--print-certs', str(apk))
    signers = re.findall(r'^Signer #\d+ certificate SHA-256 digest: ([0-9a-fA-F]+)$', verification, re.M)
    if [value.lower() for value in signers] != [fingerprint]:
        raise ValueError(f'Unexpected APK signer: {name}')
    if not re.search(r'^Verified using v2 scheme .*: true$', verification, re.M):
        raise ValueError(f'APK v2 signature required: {name}')
    badging = output(str(tools / 'aapt'), 'dump', 'badging', str(apk))
    package = re.search(r"^package: name='([^']+)' versionCode='(\d+)' versionName='([^']+)'", badging, re.M)
    if not package or package.groups() != ('com.hentaipark.hentai_park', str(offset * 1000 + int(build)), version):
        raise ValueError(f'Unexpected APK package/version: {name}')
    if not re.search(r"^native-code: '" + re.escape(abi) + r"'\s*$", badging, re.M):
        raise ValueError(f'Unexpected APK architecture: {name}')
    with zipfile.ZipFile(apk) as archive:
        if f'lib/{abi}/libpark_ffi.so' not in archive.namelist():
            raise ValueError(f'Native application core missing: {name}')
    expected.update([name, name + '.sha256'])
    results.append({'file': name, 'sha256': digest, 'abi': abi})
if {p.name for p in distribution.iterdir()} != expected:
    raise ValueError('Unexpected or missing files in Android distribution')
report = {'source_commit': os.environ['GITHUB_SHA'], 'version': version, 'build': int(build),
          'signing_certificate_sha256': fingerprint, 'packages': results}
(distribution / 'android-release-verification.json').write_text(json.dumps(report, indent=2) + '\n')
print(json.dumps(report, indent=2))
