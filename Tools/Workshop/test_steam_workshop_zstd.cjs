// Run with Node.js 24 and a C compiler: node Tools/Workshop/test_steam_workshop_zstd.cjs
// Set CC to a C compiler path, or CXX to compile both sources as C++11.
const assert = require('node:assert/strict');
const { spawnSync } = require('node:child_process');
const { mkdtempSync, readFileSync, rmSync, writeFileSync } = require('node:fs');
const os = require('node:os');
const path = require('node:path');
const { after, before, test } = require('node:test');
const { constants, crc32, zstdCompressSync } = require('node:zlib');

const harness = String.raw`
#include "PSZstdDecode.h"
#include <stdio.h>
#include <stdlib.h>
#ifdef _WIN32
#include <fcntl.h>
#include <io.h>
#endif

int main(int argc, char **argv)
{
    if (argc != 3) return 2;
#ifdef _WIN32
    if (_setmode(_fileno(stdin), _O_BINARY) == -1 ||
        _setmode(_fileno(stdout), _O_BINARY) == -1) return 2;
#endif
    size_t inputSize = (size_t)strtoul(argv[1], NULL, 10);
    size_t outputSize = (size_t)strtoul(argv[2], NULL, 10);
    unsigned char *input = inputSize ? (unsigned char *)malloc(inputSize) : NULL;
    unsigned char *output = outputSize ? (unsigned char *)malloc(outputSize) : NULL;
    if ((inputSize && (!input || fread(input, 1, inputSize, stdin) != inputSize)) ||
        (outputSize && !output)) return 2;
    int decoded = PSZstdDecode(input, inputSize, output, outputSize);
    int status = decoded == 1 ? 0 : decoded == 0 ? 1 : 2;
    if (status == 0 && outputSize && fwrite(output, 1, outputSize, stdout) != outputSize)
        status = 2;
    free(output);
    free(input);
    return status;
}
`;

let temporaryDirectory;
let executable;
before(() => {
  temporaryDirectory = mkdtempSync(path.join(os.tmpdir(), 'ps-zstd-test-'));
  const harnessPath = path.join(temporaryDirectory, 'decode.c');
  executable = path.join(temporaryDirectory, process.platform === 'win32' ? 'decode.exe' : 'decode');
  writeFileSync(harnessPath, harness);
  const compiler = process.env.CXX || process.env.CC || 'cc';
  const language = process.env.CXX ? ['-x', 'c++', '-std=c++11', '-fno-exceptions'] : ['-std=c99'];
  const compile = spawnSync(compiler, [
    ...language, '-O2', '-I', __dirname,
    path.join(__dirname, 'PSZstdDecode.c'), harnessPath, '-o', executable,
  ], { encoding: 'utf8' });
  assert.ifError(compile.error);
  assert.equal(compile.status, 0, compile.stdout + compile.stderr);
});

after(() => {
  if (temporaryDirectory) rmSync(temporaryDirectory, { recursive: true, force: true });
});

function decode(input, outputSize) {
  const result = spawnSync(executable, [input.length, outputSize].map(String), {
    input,
    maxBuffer: outputSize + 65536,
  });
  assert.ifError(result.error);
  assert.equal(result.signal, null);
  return result;
}

function expectDecoded(input, output) {
  const result = decode(input, output.length);
  assert.equal(result.status, 0, result.stderr.toString());
  assert.deepEqual(result.stdout, output);
}

function expectRejected(input, outputSize) {
  const result = decode(input, outputSize);
  assert.equal(result.status, 1, result.stderr.toString());
  assert.equal(result.stdout.length, 0);
}

function frame(data, { checksum = true, knownSize = true, level = 3 } = {}) {
  const encoded = zstdCompressSync(data, {
    params: {
      [constants.ZSTD_c_checksumFlag]: Number(checksum),
      [constants.ZSTD_c_contentSizeFlag]: Number(knownSize),
      [constants.ZSTD_c_compressionLevel]: level,
    },
  });
  assert.equal(encoded.readUInt32LE(0), 0xfd2fb528);
  assert.equal(Boolean(encoded[4] & 0x04), checksum);
  if (!knownSize) assert.equal(encoded[4] & 0xe0, 0, 'expected no frame content size');
  return encoded;
}

function blockTypesAndPayloads(encoded) {
  const descriptor = encoded[4];
  const singleSegment = Boolean(descriptor & 0x20);
  const contentSizeBytes = [singleSegment ? 1 : 0, 2, 4, 8][descriptor >>> 6];
  const dictionaryIDBytes = [0, 1, 2, 4][descriptor & 3];
  let blockOffset = 5 + (singleSegment ? 0 : 1) + dictionaryIDBytes + contentSizeBytes;
  const blocks = [];
  let lastBlock;
  do {
    const header = encoded.readUIntLE(blockOffset, 3);
    const type = (header >>> 1) & 3;
    const size = type === 1 ? 1 : header >>> 3;
    blockOffset += 3;
    assert.ok(blockOffset + size <= encoded.length, 'block payload fits frame');
    blocks.push({ type, payload: encoded.subarray(blockOffset, blockOffset + size) });
    blockOffset += size;
    lastBlock = header & 1;
  } while (!lastBlock);
  return blocks;
}

function entropyModes(payload) {
  const literalType = payload[0] & 3;
  const format = (payload[0] >>> 2) & 3;
  let sequenceOffset;
  if (literalType < 2) {
    const headerSize = [1, 2, 1, 3][format];
    const rawSize = payload.readUIntLE(0, headerSize) >>> (headerSize === 1 ? 3 : 4);
    sequenceOffset = headerSize + (literalType === 1 ? 1 : rawSize);
  } else {
    const headerSize = [3, 3, 4, 5][format];
    const compressedSize = Math.floor(payload.readUIntLE(0, headerSize) / 2 ** (headerSize * 4 + 2));
    sequenceOffset = headerSize + compressedSize;
  }
  const sequenceCountByte = payload.readUInt8(sequenceOffset);
  if (sequenceCountByte === 0) return { literalType, sequenceModes: [] };
  const countSize = sequenceCountByte === 255 ? 3 : sequenceCountByte >= 128 ? 2 : 1;
  const modes = payload.readUInt8(sequenceOffset + countSize);
  return { literalType, sequenceModes: [modes >>> 6, (modes >>> 4) & 3, (modes >>> 2) & 3] };
}

function wrap(encoded, data) {
  const header = Buffer.alloc(8);
  header.write('VSZa');
  header.writeUInt32LE(crc32(data), 4);
  const footer = Buffer.alloc(15);
  footer.writeUInt32LE(crc32(data), 0);
  footer.writeUInt32LE(data.length, 4);
  footer.writeUInt32LE(0x12345678, 8);
  footer.write('zsv', 12);
  return Buffer.concat([header, encoded, footer]);
}

function flip(input, offset) {
  const changed = Buffer.from(input);
  changed[offset] ^= 1;
  return changed;
}

function binary(length) {
  const bytes = Buffer.alloc(length);
  let state = 0x12345678;
  for (let i = 0; i < length; i++) {
    state ^= state << 13;
    state ^= state >>> 17;
    state ^= state << 5;
    bytes[i] = state & 0xff;
  }
  return bytes;
}

const vectors = [
  ['empty', Buffer.alloc(0)],
  ['binary', binary(140000), { checksum: false }],
  ['XML', Buffer.from('<items>' + '<item name="测试"/>'.repeat(100) + '</items>')],
  ['JSON without declared content size', Buffer.from(JSON.stringify(Array(100).fill({ id: 99, name: '测试' }))), { knownSize: false }],
  ['text', Buffer.from('Steam Workshop\nLine with UTF-8 字符\n'.repeat(500)), { checksum: false }],
  ['multi-megabyte', Buffer.concat([binary(2 << 20), Buffer.alloc(1 << 20, 0x41)])],
];

for (const [name, output, options] of vectors) {
  test(`${name} decodes as raw Zstandard and Steam VSZa`, () => {
    const encoded = frame(output, options);
    expectDecoded(encoded, output);
    expectDecoded(wrap(encoded, output), output);
  });
}

test('elementary raw and RLE blocks and reference-compressed blocks decode', () => {
  // Single-segment frames with one-byte content sizes and a single last block.
  const raw = Buffer.from([0x28, 0xb5, 0x2f, 0xfd, 0x20, 3, 0x19, 0, 0, 7, 0, 0xff]);
  const rle = Buffer.from([0x28, 0xb5, 0x2f, 0xfd, 0x20, 20, 0xa3, 0, 0, 0x41]);
  const text = Buffer.from('Workshop compressed block\n'.repeat(100));
  const compressed = frame(text);
  for (const [encoded, output, blockType] of [
    [raw, Buffer.from([7, 0, 0xff]), 0],
    [rle, Buffer.alloc(20, 0x41), 1],
    [compressed, text, 2],
  ]) {
    assert.equal(blockTypesAndPayloads(encoded)[0].type, blockType);
    expectDecoded(encoded, output);
    expectDecoded(wrap(encoded, output), output);
  }
});

test('Windows DLL bytes decode as raw Zstandard and Steam VSZa', () => {
  const output = readFileSync(path.join(__dirname, '../../UnityProject/Assets/Plugins/CsvExport.dll'));
  assert.equal(output.toString('ascii', 0, 2), 'MZ');
  const peOffset = output.readUInt32LE(0x3c);
  assert.equal(output.readUInt32LE(peOffset), 0x4550);
  assert.ok(output.readUInt16LE(peOffset + 22) & 0x2000, 'expected IMAGE_FILE_DLL');
  const encoded = frame(output);
  expectDecoded(encoded, output);
  expectDecoded(wrap(encoded, output), output);
});

test('repeat offsets decode with three RLE sequence tables', () => {
  const singleSegmentHeader = [0x28, 0xb5, 0x2f, 0xfd, 0x20, 12];
  const historyBlock = [0x40, 0, 0, ...Buffer.from('abcdefgh')];
  const lastCompressedBlockHeader = [0x45, 0, 0];
  const oneSequenceWithRleTables = [1, 0x54];
  for (const [literalType, offsetCode, extraBitsAndEndMarker, expected] of [
    [0, 0, 1, 'abcdefghXXXX'],
    [0, 1, 2, 'abcdefghXfgh'],
    [1, 1, 3, 'abcdefghXbcd'],
  ]) {
    const encoded = Buffer.from([
      ...singleSegmentHeader,
      ...historyBlock,
      ...lastCompressedBlockHeader,
      0x08 | literalType, 'X'.charCodeAt(0), // One raw or RLE literal.
      ...oneSequenceWithRleTables,
      1, offsetCode, 0, // RLE symbols for literal length, offset, and match length.
      extraBitsAndEndMarker,
    ]);
    const blocks = blockTypesAndPayloads(encoded);
    assert.deepEqual(blocks.map(({ type }) => type), [0, 2]);
    assert.deepEqual(entropyModes(blocks[1].payload), { literalType, sequenceModes: [1, 1, 1] });
    const output = Buffer.from(expected);
    expectDecoded(encoded, output);
    expectDecoded(wrap(encoded, output), output);
  }
});

test('large entropy-coded data decodes as raw Zstandard and Steam VSZa', (context) => {
  const samples = binary(3 << 20);
  const alphabet = 'AAAAAAAABBBBCCDDEEFFGHIJKLMNOPQRSTUVWXYZ';
  const output = Buffer.alloc(samples.length);
  for (let i = 0; i < output.length; i++) output[i] = alphabet.charCodeAt(samples[i] % alphabet.length);
  const encoded = frame(output, { level: 7 });
  const compressedBlocks = blockTypesAndPayloads(encoded).filter(({ type }) => type === 2);
  assert.ok(compressedBlocks.length > 1, 'test payload should span multiple compressed blocks');
  const modes = compressedBlocks.map(({ payload }) => entropyModes(payload));
  const literals = [...new Set(modes.map(({ literalType }) => literalType))].sort();
  const sequences = [...new Set(modes.flatMap(({ sequenceModes }) => sequenceModes))].sort();
  context.diagnostic(`literal modes: ${literals.join(', ')} (2 Huffman, 3 treeless)`);
  context.diagnostic(`sequence table modes: ${sequences.join(', ')} (2 FSE, 3 repeat)`);
  expectDecoded(encoded, output);
  expectDecoded(wrap(encoded, output), output);
});

test('invalid Zstandard frames are rejected', () => {
  const output = Buffer.from('Known data'.repeat(100));
  const encoded = frame(output, { knownSize: false });
  const malformed = [
    Buffer.alloc(0),
    encoded.subarray(0, 4),
    encoded.subarray(0, -1),
    flip(encoded, 0),
    flip(encoded, encoded.length - 1),
    Buffer.concat([encoded, Buffer.from([0])]),
  ];
  for (const input of malformed) expectRejected(input, output.length);
  expectRejected(encoded, output.length - 1);
  expectRejected(encoded, output.length + 1);
});

test('invalid VSZa headers, frames and footers are rejected', () => {
  const output = Buffer.from('Workshop chunk'.repeat(50));
  const encoded = frame(output);
  const wrapped = wrap(encoded, output);
  const malformed = [
    wrapped.subarray(0, 8),
    wrapped.subarray(0, -1),
    flip(wrapped, 3),
    flip(wrapped, 4),
    flip(wrapped, wrapped.length - 15),
    flip(flip(wrapped, 4), wrapped.length - 15),
    flip(wrapped, wrapped.length - 11),
    flip(wrapped, wrapped.length - 1),
    wrap(flip(encoded, encoded.length - 1), output),
    wrap(encoded.subarray(0, -1), output),
  ];
  for (const input of malformed) expectRejected(input, output.length);
  expectRejected(wrapped, output.length - 1);
  expectRejected(wrapped, output.length + 1);
});
