import { readFile } from 'node:fs/promises';
import { createConnection, isIPv4 } from 'node:net';
import { AsyncLocalStorage } from 'node:async_hooks';
import { diagnostics } from './diagnostics.mjs';
import { parseFrameHeader, maxFrameSize } from './screenshot.mjs';

const signals = new AsyncLocalStorage();
export const withSignal = (signal, action) => signals.run(signal, action);
export const checkCancellation = () => signals.getStore()?.throwIfAborted();

export async function endpoint() {
  let config = {};
  if (!process.env.XBDM_HOST || !process.env.XBDM_PORT) {
    try { config = JSON.parse(await readFile(new URL('./xbox.json', import.meta.url), 'utf8')) ?? {}; }
    catch (error) { if (error.code !== 'ENOENT' && !(error instanceof SyntaxError)) throw error; }
  }
  const host = process.env.XBDM_HOST || config.host;
  const port = Number(process.env.XBDM_PORT || config.port || 730);
  if (typeof host !== 'string' || !isIPv4(host)) {
    throw new Error('Set host in xbox.json to the IPv4 address shown on your Xbox 360.');
  }
  if (!Number.isInteger(port) || port < 1 || port > 65535) {
    throw new Error('XBDM port must be a number from 1 to 65535.');
  }
  const [a,b] = host.split('.').map(Number);
  const local = a === 127 || a === 10 || (a === 172 && b >= 16 && b <= 31) || (a === 192 && b === 168);
  if (!local && !process.argv.includes('--confirm-host=' + host)) {
    throw new Error('XBDM uses unencrypted, unauthenticated TCP. Confirm this non-private address in the app before connecting: ' + host);
  }
  return { host, port };
}

function responseReader(socket, limit) {
  const chunks = socket[Symbol.asyncIterator]();
  let pending = Buffer.alloc(0);
  let received = 0;
  async function more() {
    const { value, done } = await chunks.next();
    if (done) throw new Error('XBDM closed the connection before finishing the reply.');
    received += value.length;
    if (received > limit) throw new Error('XBDM reply exceeded the allowed size.');
    pending = pending.length ? Buffer.concat([pending, value]) : value;
  }
  function take(length) {
    const result = pending.subarray(0, length);
    pending = pending.subarray(length);
    return result;
  }
  async function line() {
    for (;;) {
      const end = pending.indexOf(10);
      if (end > 65536 || (end < 0 && pending.length > 65536)) throw new Error('XBDM sent an oversized line.');
      if (end >= 0) return take(end + 1).toString('latin1').replace(/\r?\n$/, '');
      await more();
    }
  }
  async function bytes(length) {
    if (pending.length >= length) return take(length);
    const data = Buffer.allocUnsafe(length);
    let filled = 0;
    while (filled < length) {
      if (!pending.length) await more();
      const piece = take(Math.min(pending.length, length - filled));
      filled += piece.copy(data, filled);
    }
    return data;
  }
  return { line, bytes };
}

function status(line) {
  const match = /^(\d{3})[- ]\s*(.*)$/.exec(line);
  if (!match) throw new Error('Expected an XBDM status line. Check the Xbox address and port.');
  return { code: Number(match[1]), message: match[2] };
}

const plainCommands = new Set(['systeminfo', 'drivelist', 'help', 'modules', 'screenshot',
  ...diagnostics.map(([, command]) => command)]);
const pathCommands = new Set(['dirlist', 'getfileattributes', 'drivefreespace', 'getfile', 'xbeinfo']);
export function readCommandNames() {
  return [...plainCommands, ...pathCommands, 'querypc', 'threadinfo', 'modsections'].map(command => command.split(' ')[0]);
}
export const maxFileChunk = 32768;

export async function query(verb, path, range) {
  let command = verb;
  if (pathCommands.has(verb)) {
    command += ' name="' + xboxPath(path) + '"';
    if (verb === 'getfile') {
      if (!Number.isInteger(range?.offset) || range.offset < 0 || range.offset > 0xffffffff
          || !Number.isInteger(range.length) || range.length < 1 || range.length > maxFileChunk) {
        throw new Error('Invalid file byte range.');
      }
      command += ' offset=0x' + range.offset.toString(16) + ' size=0x' + range.length.toString(16);
    }
  } else if (verb === 'querypc') {
    if (typeof path !== 'string' || !path.length || path.length > 255 || /[^\x20-\x7e]|"/.test(path)) {
      throw new Error('Supply a printable counter name from xbox_performance_counters.');
    }
    if (!Number.isInteger(range) || range < 0 || range > 0xffffffff) throw new Error('Invalid 32-bit counter type.');
    command += ' name="' + path + '" type=0x' + range.toString(16);
  } else if (verb === 'threadinfo') {
    if (!Number.isInteger(path) || path < -0x80000000 || path > 0xffffffff) throw new Error('Invalid 32-bit thread ID.');
    command += ' thread=0x' + (path >>> 0).toString(16);
  } else if (verb === 'modsections') {
    if (typeof path !== 'string' || !path.length || path.length > 255 || /[^\x20-\x7e]|["\\/]/.test(path)) {
      throw new Error('Supply a module name from xbox_loaded_modules.');
    }
    command += ' name="' + path + '"';
  } else if (verb !== undefined && !plainCommands.has(verb)) {
    throw new Error('Unknown read operation.');
  }
  return session(verb === 'screenshot' ? maxFrameSize + 131072 : 4 * 1024 * 1024, async ({ host, port, greeting, send, reader }) => {
    if (!command) return { host, port, greeting };
    const reply = await send(command);
    return readReply(verb, range, reader, reply);
  });
}

// Internal transport for typed operations. The desktop worker only dispatches named actions.
export async function session(limit, run) {
  const { host, port } = await endpoint();
  checkCancellation();
  const socket = createConnection({ host, port, signal: signals.getStore() });
  socket.setTimeout(8000, () => socket.destroy(new Error('XBDM timed out after 8 seconds without activity.')));
  const reader = responseReader(socket, limit);
  try {
    const greeting = status(await reader.line());
    if (greeting.code !== 201) throw new Error('Unexpected XBDM greeting: ' + greeting.message);
    const write = bytes => new Promise((resolve, reject) => socket.write(bytes, error => error ? reject(error) : resolve()));
    const reply = async () => status(await reader.line());
    async function send(line) {
      if (!line || /[^\x20-\x7e]/.test(line)) throw new Error('Invalid command line.');
      await write(Buffer.from(line + '\r\n', 'latin1'));
      return reply();
    }
    return await run({ host, port, greeting: greeting.message, send, reader, write, reply });
  } catch (error) {
    throw new Error(host + ':' + port + ' — ' + error.message);
  } finally {
    socket.destroy();
  }
}

async function readReply(verb, range, reader, reply) {
    if (verb === 'screenshot') {
      if (reply.code !== 203) throw new Error('XBDM ' + reply.code + ': ' + reply.message);
      const meta = parseFrameHeader(await reader.line());
      return { meta, data: await reader.bytes(meta.framebuffersize) };
    }
    if (verb === 'getfile') {
      if (reply.code !== 203) throw new Error('XBDM ' + reply.code + ': ' + reply.message);
      const header = await reader.bytes(4);
      if (header.readUInt32LE() !== range.length && header.readUInt32BE() !== range.length) {
        throw new Error('XBDM returned a different file length than requested. Check whether the file changed or the monitor supports ranged reads.');
      }
      return await reader.bytes(range.length);
    }
    if (reply.code === 200) return [reply.message];
    if (reply.code !== 202) throw new Error('XBDM ' + reply.code + ': ' + reply.message);
    const records = [];
    for (;;) {
      const line = await reader.line();
      if (line === '.') return records;
      records.push(line);
    }
}

export function xboxPath(path) {
  if (typeof path !== 'string' || path.length > 255 || /[^\x20-\x7e]|["*?<>|]/.test(path)) {
    throw new Error('Use a printable ASCII Xbox path of up to 255 characters.');
  }
  const normalized = path.replaceAll('/', '\\');
  if (normalized.split('\\').some(segment => segment === '.' || segment === '..')) {
    throw new Error('Use an absolute Xbox path without dot segments.');
  }
  if (!/^[A-Za-z0-9_-]+:(?:\\[^:]*)?$/.test(normalized)) {
    throw new Error('Use a drive path such as Hdd1:\\Content.');
  }
  return normalized.endsWith(':') ? normalized + '\\' : normalized;
}
