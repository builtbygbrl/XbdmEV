import { crc32, deflateSync } from 'node:zlib';

export const maxFrameSize = 16 * 1024 * 1024;

export function parseFrameHeader(line) {
  const fields = Object.fromEntries(Array.from(
    line.matchAll(/(?:^|[\s,])([a-z]+)=(0x[0-9a-f]+|\d+)(?=[\s,]|$)/gi),
    ([, key, value]) => [key.toLowerCase(), Number(value)]));
  for (const key of ['width', 'height', 'pitch', 'format', 'framebuffersize']) {
    if (!Number.isSafeInteger(fields[key]) || fields[key] <= 0 || fields[key] > 0xffffffff) {
      throw new Error('Invalid screenshot header field: ' + key);
    }
  }
  if (fields.framebuffersize > maxFrameSize || fields.width * fields.height * 4 > maxFrameSize) {
    throw new Error('Screenshot exceeds the 16 MiB frame limit.');
  }
  return fields;
}

// Xenos 32-bpp tile address. Pitch is supplied in pixels, including row padding.
function pixelAddress(x, y, pitch) {
  const tile = (Math.floor(x / 32) + Math.floor(y / 32) * Math.ceil(pitch / 32)) * 512;
  const micro = ((x & 7) + (y & 6) * 4) * 4;
  const offset = tile + (micro & ~15) * 2 + (micro & 15) + (y & 8) * 32 + (y & 1) * 16;
  const bank = (((y & 8) / 4 + Math.floor(x / 8)) & 3) * 64;
  return (offset & ~511) * 8 + (y & 16) * 128 + (offset & 448) * 4 + bank + (offset & 63);
}

function pngChunk(type, body) {
  const chunk = Buffer.alloc(body.length + 12);
  chunk.writeUInt32BE(body.length);
  chunk.write(type, 4, 'ascii');
  body.copy(chunk, 8);
  chunk.writeUInt32BE(crc32(chunk.subarray(4, -4)), chunk.length - 4);
  return chunk;
}

export function frameToPng({ meta, data }, layout) {
  const { width, height, pitch, offsetx = 0, offsety = 0 } = meta;
  const format = meta.format & 0x7fffffff;
  if (format !== 0x18280186 && format !== 0x182801b6) {
    throw new Error('Unsupported screenshot pixel format: 0x' + meta.format.toString(16));
  }
  if (pitch % 4 || (offsetx + width) * 4 > pitch || (offsety + height) * pitch > data.length) {
    throw new Error('Screenshot dimensions do not fit the reported framebuffer.');
  }
  const stride = 1 + width * 3;
  const scanlines = Buffer.alloc(stride * height);
  for (let y = 0; y < height; y++) {
    let dst = y * stride + 1; // The leading zero selects PNG's unfiltered scanline.
    for (let x = 0; x < width; x++) {
      const src = layout === 'linear' ? (y + offsety) * pitch + (x + offsetx) * 4
        : pixelAddress(x + offsetx, y + offsety, pitch / 4);
      if (src + 4 > data.length) throw new Error('Screenshot tile exceeds framebuffer. Try linear layout.');
      scanlines[dst++] = data[src + 2];
      scanlines[dst++] = data[src + 1];
      scanlines[dst++] = data[src];
    }
  }
  const header = Buffer.alloc(13);
  header.writeUInt32BE(width);
  header.writeUInt32BE(height, 4);
  header[8] = 8;
  header[9] = 2;
  return Buffer.concat([Buffer.from('89504e470d0a1a0a', 'hex'), pngChunk('IHDR', header),
    pngChunk('IDAT', deflateSync(scanlines)), pngChunk('IEND', Buffer.alloc(0))]);
}
