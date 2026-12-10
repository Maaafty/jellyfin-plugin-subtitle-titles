#!/usr/bin/env python3
"""Build the linux/amd64, linux/arm64, or universal Jellyfin package, source companion and catalog manifest."""
import argparse
import hashlib
from concurrent.futures import ThreadPoolExecutor
import json
from datetime import datetime, timezone
import shlex
import shutil
import ssl
from pathlib import Path
from subprocess import run
from tempfile import TemporaryDirectory
from urllib.parse import quote, urlsplit
from zipfile import ZIP_DEFLATED, ZipFile
import tarfile
import xml.etree.ElementTree as ET

HERE = Path(__file__).resolve().parent
ROOT = HERE.parent.parent
GUID = 'ee4b9a4b-740c-49f4-b4ea-72fd212fc51e'

ORT_VERSION = '1.32.0'
ORT_ASSETS = {
    'linux-x64': (
        f'https://github.com/microsoft/onnxruntime/releases/download/v{ORT_VERSION}/onnxruntime-linux-x64-{ORT_VERSION}.tgz',
        'bb169b7e374731730d2ae406fb39de7be4b315f413a9132efe896261c31bb503',
    ),
    'linux-arm64': (
        f'https://github.com/microsoft/onnxruntime/releases/download/v{ORT_VERSION}/onnxruntime-linux-aarch64-{ORT_VERSION}.tgz',
        '81a46251dd90da4122f4b9ceb4433f836fbc79ee1eddffca7c09033af81a1939',
    ),
}

PPOCRV5_ASSETS = {
    'ch_PP-OCRv5_det_mobile.onnx': (
        'https://www.modelscope.cn/models/RapidAI/RapidOCR/resolve/v3.10.0/onnx/PP-OCRv5/det/ch_PP-OCRv5_det_mobile.onnx',
        '4d97c44a20d30a81aad087d6a396b08f786c4635742afc391f6621f5c6ae78ae',
    ),
    'ch_PP-OCRv5_rec_mobile.onnx': (
        'https://www.modelscope.cn/models/RapidAI/RapidOCR/resolve/v3.10.0/onnx/PP-OCRv5/rec/ch_PP-OCRv5_rec_mobile.onnx',
        '5825fc7ebf84ae7a412be049820b4d86d77620f204a041697b0494669b1742c5',
    ),
}

ARCH_TARGETS = {
    'x64': [('linux/amd64', 'linux-x64')],
    'arm64': [('linux/arm64', 'linux-arm64')],
    'universal': [('linux/amd64', 'linux-x64'), ('linux/arm64', 'linux-arm64')],
}
ARCH_LABELS = {
    'x64': 'Linux x86-64',
    'arm64': 'Linux ARM64',
    'universal': 'Linux x86-64 & ARM64',
}


def file_digest(path, algorithm):
    with path.open('rb') as stream:
        return hashlib.file_digest(stream, algorithm).hexdigest()


def download_verified(url, dest, expected_sha256):
    run(['curl', '-fsSL', '--retry', '3', '--max-time', '180', '-o', str(dest), url], check=True)
    actual = file_digest(dest, hashlib.sha256)
    if actual != expected_sha256:
        raise ValueError(f'Checksum mismatch for {dest.name}: expected {expected_sha256}, got {actual}')


def catalog(archive, download_base, source_name, arch):
    version = ET.parse(HERE / 'SubtitleTitles.csproj').findtext('.//Version') + '.0'
    arch_label = ARCH_LABELS[arch]
    return [{
        'guid': GUID, 'name': 'mReel Media Inspector', 'overview': 'mReel companion plugin for Jellyfin',
        'description': f'Identify and optionally rename subtitle tracks (fastText + PP-OCRv5), and detect Dolby Vision (FEL/MEL) on Blu-ray ISO/BDMV for mReel without changing media files. {arch_label}.',
        'owner': 'Mafty', 'category': 'Subtitles',
        'versions': [{'version': version, 'targetAbi': '10.11.11.0',
                      'sourceUrl': f'{download_base}/{quote(archive.name)}',
                      'checksum': file_digest(archive, lambda: hashlib.md5(usedforsecurity=False)),
                      'timestamp': datetime.now(timezone.utc).strftime('%Y-%m-%dT%H:%M:%SZ'),
                      'changelog': f'Self-contained {arch_label} installer with PP-OCRv5 bitmap OCR and dashboard. Corresponding dependency sources: {download_base}/{quote(source_name)}'}],
    }]


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('download_base', help='Base URL that will serve the ZIP and corresponding source archive')
    parser.add_argument('--arch', choices=tuple(ARCH_TARGETS.keys()), default='x64',
                        help='Target Linux architecture: x64 (default), arm64, or universal (both in one ZIP)')
    parser.add_argument('--output', type=Path, default=ROOT / 'build/jellyfin-repository')
    parser.add_argument('--manifest-only', action='store_true', help='Point the existing, already-tested ZIP at a different host')
    args = parser.parse_args()
    base = args.download_base.rstrip('/')
    url = urlsplit(base)
    if url.scheme not in ('http', 'https') or not url.hostname or url.username or url.query or url.fragment:
        parser.error('download_base must be an HTTP(S) URL without credentials, query or fragment')
    output = args.output.resolve()
    output.mkdir(parents=True, exist_ok=True)
    version = ET.parse(HERE / 'SubtitleTitles.csproj').findtext('.//Version')
    name = f'mafty-subtitle-titles-{version}-linux-{args.arch}'
    archive = output / f'{name}.zip'
    source = output / f'{name}-dependency-sources.tar'
    if args.manifest_only:
        if not archive.is_file() or not source.is_file():
            parser.error('build the ZIP and source companion first')
        write_manifest(output, archive, source, base, args.arch)
        return
    if archive.exists() or source.exists():
        parser.error('versioned archives are immutable; increment the version or build into a new --output directory')
    targets = ARCH_TARGETS[args.arch]
    with TemporaryDirectory(prefix='package-', dir=output) as tmp:
        stage = Path(tmp)
        shutil.copyfile(builder_ca_bundle(), stage / 'builder-ca.pem')
        download_verified(
            'https://ffmpeg.org/releases/ffmpeg-7.1.3.tar.xz',
            stage / 'ffmpeg-7.1.3.tar.xz',
            'f0bf043299db9e3caacb435a712fc541fbb07df613c4b893e8b77e67baf3adbe',
        )
        run(['dotnet', 'build', str(HERE / 'SubtitleTitles.csproj'), '-c', 'Release', '--artifacts-path', str(ROOT / 'build/jellyfin'), '-p:NuGetAudit=false'], check=True)

        shared_model = stage / 'lid.176.ftz'
        download_verified(
            'https://dl.fbaipublicfiles.com/fasttext/supervised-models/lid.176.ftz',
            shared_model,
            '8f3472cfe8738a7b6099e8e999c3cbfae0dcd15696aac7d7738a8039db603e83',
        )
        shared_ppocr = stage / 'shared-ppocrv5'
        shared_ppocr.mkdir(parents=True, exist_ok=True)
        for filename, (asset_url, digest) in PPOCRV5_ASSETS.items():
            download_verified(asset_url, shared_ppocr / filename, digest)

        runtimes = []
        for platform, runtime_name in targets:
            ort_url, ort_sha = ORT_ASSETS[runtime_name]
            download_verified(ort_url, stage / f'onnxruntime-{runtime_name}.tgz', ort_sha)
            run(['docker', 'run', '--rm', '--platform', platform, '-v', f'{stage}:/out', '-v',
                 f'{HERE / "package-runtime.sh"}:/package-runtime.sh:ro', '-v', f'{HERE / "bitmap-ocr.cpp"}:/bitmap-ocr.cpp:ro',
                 '-v', f'{stage / "builder-ca.pem"}:/builder-ca.pem:ro',
                 'debian:bookworm-slim', '/bin/bash', '/package-runtime.sh'], check=True)
            runtime_dir = stage / 'runtime' / runtime_name
            shutil.copyfile(shared_model, runtime_dir / 'lid.176.ftz')
            (runtime_dir / 'licenses/fasttext-model.txt').write_text(
                'fastText language identification model (lid.176.ftz), Meta / Facebook Research\n'
                'https://fasttext.cc/docs/en/language-identification.html\n'
                'Creative Commons Attribution-ShareAlike 3.0: https://creativecommons.org/licenses/by-sa/3.0/\n',
                encoding='utf-8')
            install_ppocr_models(shared_ppocr, runtime_dir)
            runtimes.append(runtime_name)

        dll = ROOT / 'build/jellyfin/bin/SubtitleTitles/release/Jellyfin.Plugin.MaftySubtitleTitles.dll'
        build_zip(stage, stage / archive.name, dll)
        build_sources(stage, stage / source.name, runtimes)
        publish_package(stage, output, archive.name, source.name, base, args.arch)
    print(archive, source, output / 'manifest.json', sep='\n')


def builder_ca_bundle():
    configured = ssl.get_default_verify_paths().cafile
    candidates = [configured, '/etc/ssl/certs/ca-certificates.crt', '/etc/ssl/cert.pem',
                  '/etc/pki/tls/certs/ca-bundle.crt']
    for candidate in candidates:
        if not candidate:
            continue
        path = Path(candidate)
        if path.is_file():
            return path
    raise FileNotFoundError('No CA bundle found; set SSL_CERT_FILE to a trusted PEM bundle for the Docker builder')


def publish_package(stage, output, archive_name, source_name, base, arch):
    manifest = stage / 'manifest.json'
    manifest.write_text(json.dumps(catalog(stage / archive_name, base, source_name, arch), indent=2) + '\n')
    published = []
    try:
        for name in (archive_name, source_name):
            destination = output / name
            destination.hardlink_to(stage / name)
            published.append(destination)
        manifest.replace(output / manifest.name)
    except OSError:
        for destination in reversed(published):
            destination.unlink()
        raise


def install_ppocr_models(shared_ppocr, runtime):
    models = runtime / 'ppocrv5'
    models.mkdir(exist_ok=True)
    for filename in PPOCRV5_ASSETS:
        shutil.copyfile(shared_ppocr / filename, models / filename)
    (runtime / 'licenses/ppocrv5.txt').write_text(
        'PP-OCRv5 Mobile ONNX models (PaddleOCR / RapidOCR), Apache License 2.0\n'
        'https://github.com/PaddlePaddle/PaddleOCR\n'
        'https://github.com/RapidAI/RapidOCR\n',
        encoding='utf-8')


def build_zip(stage, archive, dll):
    with ZipFile(archive, 'w', ZIP_DEFLATED, compresslevel=6) as zipfile:
        zipfile.write(dll, dll.name)
        for file in sorted((stage / 'runtime').rglob('*')):
            if file.is_file():
                zipfile.write(file, file.relative_to(stage))


def build_sources(stage, source, runtimes):
    entries = {}
    for runtime_name in runtimes:
        for line in (stage / f'source-uris-{runtime_name}').read_text().splitlines():
            if not line.startswith("'"):
                continue
            url, filename, size, checksum = shlex.split(line)
            if Path(filename).name != filename or urlsplit(url).hostname != 'deb.debian.org':
                raise ValueError(f'Unexpected Debian source URI: {line}')
            algorithm, digest = checksum.split(':', 1)
            if algorithm != 'SHA256':
                raise ValueError(f'Missing Debian SHA-256: {filename}')
            entries[filename] = (url, int(size), digest)
    if not entries:
        raise ValueError('No Debian source archives found')
    directory = stage / 'source-packages'
    directory.mkdir(exist_ok=True)

    def fetch(entry):
        filename, (url, size, checksum) = entry
        path = directory / filename
        if not path.is_file() or path.stat().st_size != size:
            run(['curl', '-fsSL', '--retry', '2', '--max-time', '210', '-o', str(path), url], check=True)
        with path.open('rb') as file:
            if path.stat().st_size != size or hashlib.file_digest(file, 'sha256').hexdigest() != checksum:
                raise ValueError(f'Debian source checksum mismatch: {filename}')
        return path

    with ThreadPoolExecutor(max_workers=8) as pool:
        paths = list(pool.map(fetch, sorted(entries.items())))
    with tarfile.open(source, 'w') as tar:
        for file in paths:
            tar.add(file, arcname=file.name)
        for runtime_name in runtimes:
            arcname = 'packages.tsv' if len(runtimes) == 1 else f'packages-{runtime_name}.tsv'
            tar.add(stage / f'runtime/{runtime_name}/licenses/packages.tsv', arcname=arcname)
        tar.add(stage / 'ffmpeg-7.1.3.tar.xz', arcname='ffmpeg-7.1.3.tar.xz')
        tar.add(HERE / 'package-runtime.sh', arcname='package-runtime.sh')
        tar.add(HERE / 'bitmap-ocr.cpp', arcname='bitmap-ocr.cpp')


def write_manifest(output, archive, source, base, arch):
    with TemporaryDirectory(prefix='manifest-', dir=output) as tmp:
        manifest = Path(tmp) / 'manifest.json'
        manifest.write_text(json.dumps(catalog(archive, base, source.name, arch), indent=2) + '\n')
        manifest.replace(output / manifest.name)
    print(archive, source, output / 'manifest.json', sep='\n')


if __name__ == '__main__':
    main()
