import assert from 'node:assert/strict';
import { spawn } from 'node:child_process';
import { once } from 'node:events';
import { fileURLToPath } from 'node:url';
import { copyFile, mkdir, mkdtemp, readFile, rm, writeFile } from 'node:fs/promises';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import { createServer } from 'node:net';
import { createSocket } from 'node:dgram';
import { createInterface } from 'node:readline';
import test from 'node:test';
import { inflateSync } from 'node:zlib';
import { endpoint } from './xbdm.mjs';

test('non-private environment addresses require confirmation for that exact host', async t => {
  const saved = { XBDM_HOST: process.env.XBDM_HOST, XBDM_PORT: process.env.XBDM_PORT };
  t.after(() => {
    for (const [name,value] of Object.entries(saved)) {
      if (value === undefined) delete process.env[name]; else process.env[name] = value;
    }
  });
  process.env.XBDM_PORT = '730';
  for (const host of ['10.0.0.1', '172.16.0.1', '172.31.255.255', '192.168.1.1', '127.0.0.1']) {
    process.env.XBDM_HOST = host;
    assert.equal((await endpoint()).host, host);
  }
  process.argv.push('--confirm-host=203.0.113.8');
  try {
    for (const host of ['172.15.0.1', '172.32.0.1', '203.0.113.9']) {
      process.env.XBDM_HOST = host;
      await assert.rejects(endpoint(), /Confirm this non-private address/);
    }
    process.env.XBDM_HOST = '203.0.113.8';
    assert.equal((await endpoint()).host, process.env.XBDM_HOST);
  } finally { process.argv.pop(); }
});

test('Standalone console inspections over XBDM', { timeout: 60000 }, async t => {
  const commands = [];
  const file = Buffer.from([0x41, 0x0d, 0x0a, 0, 0xff]);
  const diagnostics = [
    ['xbox_console_name', 'dbgname', 'Lab Xbox'], ['xbox_console_type', 'consoletype', 'type=testkit'],
    ['xbox_monitor_version', 'dmversion', '2.0'], ['xbox_console_features', 'consolefeatures', 'features=1'],
    ['xbox_console_time', 'systime', 'high=1 low=20'], ['xbox_title_address', 'altaddr', 'addr=0x01020304'],
    ['xbox_running_title', 'xbeinfo running', 'name="game.xex"'], ['xbox_process_id', 'getpid', 'pid=17'],
    ['xbox_thread_ids', 'threads', '-1'], ['xbox_console_memory', 'consolemem', 'consolemem=0x1'],
    ['xbox_debug_memory_size', 'debugmemsize', '32'], ['xbox_dump_mode', 'dumpmode', 'disabled'],
    ['xbox_dump_settings', 'dumpsettings', 'fmt=partial'], ['xbox_performance_counters', 'pclist', 'name="Frames"'],
    ['xbox_monitor_help', 'help', 'screenshot'],
    ['xbox_network_addresses', 'getnetaddrs', 'title=0x01020304'], ['xbox_socket_info', 'getsockinfo', 'socket=1'],
  ];
  const simpleReplies = new Map(diagnostics.map(([, wire, reply]) => [wire, reply]));
  let screenMode = 'ok', stallVersion = false;
  const windowTraffic = [];
  let connectionNumber = 0;
  const monitor = createServer(socket => {
    const connection = ++connectionNumber;
    const respond = data => stallVersion ? socket.write(data) : socket.end(data);
    socket.on('error', () => {});
    socket.write('201- connected\r');
    setImmediate(() => socket.write('\n'));
    const input = createInterface({ input: socket });
    input.on('line', command => {
      if (socket.writableEnded) return;
      commands.push(command);
      if (stallVersion) windowTraffic.push({connection, command});
      if (stallVersion && command === 'dmversion') return;
      if (/^notify reconnectport=\d+$/.test(command)) {
        socket.write('205- now a notification channel\r\ndebugstr string=hello\r\n');
        return;
      }
      if (command === 'getfileattributes name="Usb0:\\resume.bin"') {
        socket.end('200- sizehi=0 sizelo=70000\r\n'); return;
      }
      if (command.startsWith('getfile name="Usb0:\\resume.bin"')) {
        const [,pos,len]=/offset=(0x[0-9a-f]+) size=(0x[0-9a-f]+)/.exec(command);
        const start=Number(pos), size=Number(len), prefix=Buffer.alloc(4);
        const block=Buffer.alloc(size);
        for(let i=0;i<size;i++) block[i]=(start+i)%251;
        prefix.writeUInt32BE(size);
        socket.end(Buffer.concat([Buffer.from('203- bytes\r\n'),prefix,block])); return;
      }
      if (simpleReplies.has(command)) respond('202- multiline\r\n' + simpleReplies.get(command) + '\r\n.\r\n');
      else if(command==='getmem addr=0x82000000 length=0x8') respond('202- memory\r\n4142??4445464748\r\n.\r\n');
      else if(command==='getcontext thread=0x00000001 control int fp') respond('202- context\r\nmsr=0x00009030\r\niar=0x82000000\r\n.\r\n');
      else if (command === 'querypc name="Frame Time" type=0x10') respond('200- value=32\r\n');
      else if (command === 'modules') respond('202- modules\r\nname="my game.xex" size=0x80\r\n.\r\n');
      else if (command === 'modsections name="my game.xex"') respond('202- sections\r\nname=".text" size=64 index=0\r\n.\r\n');
      else if (command === 'threadinfo thread=0xffffffff') respond('200- priority=-1 suspend=0\r\n');
      else if (command === 'xbeinfo name="Hdd1:\\game.xex"') respond('200- timestamp=1\r\n');
      else if (command === 'screenshot') {
        const header = '203- binary\r\nwidth=2 height=2 pitch=128 format=0x98280186 offsety=0, framebuffersize=4096\r\n';
        const pixels = Buffer.alloc(4096);
        pixels.set([1, 2, 3, 255, 4, 5, 6, 255]);
        pixels.set([7, 8, 9, 255, 10, 11, 12, 255], 16);
        pixels.set([13, 14, 15, 255, 16, 17, 18, 255], 128);
        socket.write(header);
        respond(screenMode === 'truncated' ? pixels.subarray(0, 99) : pixels);
      } else if (command === 'systeminfo') respond('200- Platform=Xbox360\r\n');
      else if (command === 'drivelist') respond('202- multiline response follows\r\ndrivename="Hdd1"\r\n.\r\n');
      else if (command === 'drivefreespace name="Usb0:\\"') respond('200- totalbyteslo=0x100 freebyteslo=0x10\r\n');
      else if (command === 'dirlist name="Hdd1:\\"') respond('202- entries\r\nname="Demo.bin" sizelo=5\r\nname="Reports" directory\r\n.\r\n');
      else if (command === 'dirlist name="Hdd1:\\Reports"') respond('202- entries\r\nname="Nested.dat" sizelo=0\r\n.\r\n');
      else if (['getfileattributes name="Usb0:\\Demo.bin"', 'getfileattributes name="Hdd1:\\Demo.bin"'].includes(command)) {
        respond('202- attributes\r\nsizehi=0x0 sizelo=0x5\r\n.\r\n');
      } else if (command === 'getfileattributes name="Usb0:\\Empty"') respond('200- sizehi=0 sizelo=0\r\n');
      else if (/^getfile name="(?:Usb0|Hdd1):\\Demo\.bin"/.test(command)) {
        const range = / offset=0x([0-9a-f]+) size=0x([0-9a-f]+)$/.exec(command);
        const offset = parseInt(range[1], 16);
        const size = parseInt(range[2], 16);
        const prefix = Buffer.alloc(4);
        prefix.writeUInt32LE(size);
        socket.write(Buffer.concat([Buffer.from('203- binary follows\r\n'), prefix.subarray(0, 2)]));
        setImmediate(() => respond(Buffer.concat([prefix.subarray(2), file.subarray(offset, offset + size)])));
      } else if (command === 'dirlist name="Hdd1:\\Games"') {
        socket.write('202- multiline response follows\r\n');
        for (let i = 0; i < 105; i++) socket.write('name="Game ' + i + '" directory\r\n');
        socket.end('.\r\n');
      } else if (command === 'dirlist name="Hdd1:\\Broken"') {
        socket.end('202- multiline response follows\r\nname="Incomplete"\r\n');
      } else socket.end('402- file not found\r\n');
    });
  });
  monitor.listen(0, '127.0.0.1');
  await once(monitor, 'listening');
  t.after(() => monitor.close());

  const folder = fileURLToPath(new URL('.', import.meta.url));
  const env = { ...process.env, XBDM_HOST: '127.0.0.1', XBDM_PORT: String(monitor.address().port) };
  function run(exe, argv, args, extraEnv = {}) {
    return new Promise((resolve, reject) => {
      const child = spawn(exe, argv, { cwd: extraEnv.XBDMEV_FIXTURE_DIR || folder, env: { ...env, ...extraEnv }, windowsHide: true });
      let out = '', error = '';
      child.stdout.setEncoding('utf8').on('data', data => { out += data; });
      child.stderr.setEncoding('utf8').on('data', data => { error += data; });
      child.on('error', reject);
      child.on('close', code => code ? reject(new Error(error || 'Process exited ' + code)) : resolve(out));
      child.stdin.end(args ? JSON.stringify(args) : '');
    });
  }
  async function call(name, args = {}) {
    const argv = name === 'catalog' ? ['inspect','catalog'] : ['inspect',env.XBDM_HOST,env.XBDM_PORT,name];
    return JSON.parse(await run(fileURLToPath(new URL('./XbdmEV.exe',import.meta.url)),argv,args));
  }
  const advertised = await call('catalog');
  const expected = ['xbox_status', 'xbox_system_info', 'xbox_list_drives', 'xbox_list_directory',
    'xbox_drive_space', 'xbox_file_info', 'xbox_read_file', ...diagnostics.map(([name]) => name),
    'xbox_loaded_modules', 'xbox_module_sections', 'xbox_thread_activity', 'xbox_executable_info', 'xbox_screenshot', 'xbox_read_counter',
    'xbox_memory', 'xbox_memory_search', 'xbox_memory_regions', 'xbox_thread_context', 'xbox_thread_stop', 'xbox_debugger_status'];
  assert.deepEqual(advertised.map(tool => tool.name).sort(), expected.sort());
  for (const [name, wire, reply] of diagnostics) {
    assert.deepEqual(await call(name), [reply]);
    assert.equal(commands.at(-1), wire);
  }
  assert.deepEqual(await call('xbox_loaded_modules'), ['my game.xex']);
  assert.deepEqual(await call('xbox_module_sections', { module: 'my game.xex' }), [{ name: '.text', size: '64', index: '0' }]);
  assert.deepEqual(await call('xbox_thread_activity', { id: -1 }), { priority: '-1', suspend: '0' });
  assert.deepEqual(await call('xbox_executable_info', { path: 'Hdd1:\\game.xex' }), ['timestamp=1']);
  assert.deepEqual(await call('xbox_read_counter', { name: 'Frame Time', type: 16 }), ['value=32']);
  let tiledCapture;
  for (const [args, secondRow] of [[{}, [9, 8, 7, 12, 11, 10]], [{ layout: 'linear' }, [15, 14, 13, 18, 17, 16]]]) {
    const { png: encoded } = await call('xbox_screenshot', args);
    const png = Buffer.from(encoded, 'base64');
    if (!args.layout) tiledCapture = png;
    assert.equal(png.subarray(0, 8).toString('hex'), '89504e470d0a1a0a');
    assert.equal(png.readUInt32BE(16), 2);
    assert.equal(png.readUInt32BE(20), 2);
    const chunks = [];
    for (let p=8;p<png.length;) {
      const size=png.readUInt32BE(p);
      if (png.toString('ascii',p+4,p+8)==='IDAT') chunks.push(png.subarray(p+8,p+8+size));
      p+=12+size;
    }
    const scan=inflateSync(Buffer.concat(chunks)), rgb=[];
    assert.equal(png[25],2);
    for (let y=0;y<2;y++) {
      const filter=scan[y*7];
      for (let x=0;x<6;x++) {
        const i=y*6+x,left=x>=3?rgb[i-3]:0,up=y?rgb[i-6]:0,aboveLeft=y&&x>=3?rgb[i-9]:0;
        const p=left+up-aboveLeft;
        const distances=[left,up,aboveLeft].map(n=>Math.abs(p-n));
        const paeth=[left,up,aboveLeft][distances.indexOf(Math.min(...distances))];
        assert.ok(filter<=4);
        rgb.push((scan[y*7+1+x]+[0,left,up,Math.floor((left+up)/2),paeth][filter])&255);
      }
    }
    assert.deepEqual(rgb,[3,2,1,6,5,4,...secondRow]);
  }
  screenMode = 'truncated';
  await assert.rejects(call('xbox_screenshot'), /Incomplete file data/);
  assert.equal((await call('xbox_status')).greeting, 'connected');
  assert.deepEqual(await call('xbox_system_info'), ['Platform=Xbox360']);
  assert.deepEqual(await call('xbox_list_drives'), ['drivename="Hdd1"']);
  const list = args => call('xbox_list_directory', args);
  const first = await list({ path: 'Hdd1:/Games' });
  assert.equal(first.entries.length, 100);
  assert.equal(first.nextOffset, 100);
  const last = await list({ path: 'Hdd1:\\Games', offset: first.nextOffset });
  assert.equal(last.entries.length, 5);
  assert.equal(last.nextOffset, null);
  assert.equal(last.entries[0], 'name="Game 100" directory');
  await assert.rejects(list({ path: 'Hdd1:\\Missing' }), /402.*file not found/);
  await assert.rejects(list({ path: 'Hdd1:\\Broken' }), /disconnected/);
  const path = 'Usb0:\\Demo.bin';
  assert.match((await call('xbox_drive_space', { path: 'Usb0:' }))[0], /totalbyteslo/);
  assert.match((await call('xbox_file_info', { path }))[0], /sizelo=0x5/);
  const read = args => call('xbox_read_file', { path, ...args });
  const a = await read({ length: 3, encoding: 'utf8' });
  assert.equal(a.data, 'A\r\n');
  assert.equal(a.nextOffset, 3);
  const b = await read({ offset: a.nextOffset });
  assert.deepEqual(Buffer.from(b.data, 'base64'), file.subarray(3));
  assert.equal(b.nextOffset, null);
  assert.equal((await read({ path: 'Usb0:\\Empty' })).bytesRead, 0);
  assert.equal((await read({ offset: 5 })).nextOffset, null);
  await assert.rejects(read({ offset: 6 }));
  const before = commands.length;
  for (const [name, args] of [['xbox_console_name', { name: 'rename' }], ['xbox_module_sections', { module: 'bad"\r\nreboot' }],
    ['xbox_read_counter', { name: 'bad"\r\nstop', type: 1 }], ['xbox_read_counter', { name: 'ok', type: false }],
    ['xbox_thread_activity', { id: '1\r\nstop' }], ['xbox_screenshot', { layout: 'invalid' }]]) {
    await assert.rejects(call(name, args));
  }
  await assert.rejects(read({ path: 'Usb0:\\bad"\r\ndelete' }));
  await assert.rejects(read({ length: 32769 }));
  await assert.rejects(list({ path: 'Hdd1:\\bad"\r\nsysteminfo' }));
  await assert.rejects(list({ path: 'Hdd1:', offset: -1 }));
  await assert.rejects(list({ path: 'Hdd1:/Games/../Notes' }), /dot segments/);
  await assert.rejects(read({ path: 'Usb0:\\.\\Notes' }), /dot segments/);
  assert.equal(commands.length, before);
  if (process.argv.includes('--window')) {
    screenMode = 'ok';
    stallVersion = true;
    const isolated = await mkdtemp(join(tmpdir(),'XbdmEV-window-'));
    t.after(()=>rm(isolated,{recursive:true,force:true}));
    const app = join(isolated,'XbdmEV.exe');
    const profileDir = join(isolated,'XbdmEV');
    await mkdir(profileDir);
    const fixture = { Name:'Saved fixture', Address:env.XBDM_HOST, Port:Number(env.XBDM_PORT) };
    await writeFile(join(profileDir,'profiles.json'),JSON.stringify([fixture]));
    await writeFile(join(isolated,'export.png'),'previous screenshot');
    await copyFile(fileURLToPath(new URL('./XbdmEV.exe',import.meta.url)),app);
    const discovery = createSocket('udp4');
    discovery.bind(0,'127.0.0.1'); await once(discovery,'listening');
    t.after(()=>discovery.close());
    const lookups = [];
    discovery.on('message',(packet,from) => {
      lookups.push([...packet]);
      const name=packet.subarray(2).toString('ascii');
      const answer=Buffer.from(name==='Lab Xbox'?'LAB XBOX':'No match','ascii');
      discovery.send(Buffer.concat([Buffer.from([2,answer.length]),answer]),from.port,from.address);
    });
    await run(app, ['--ui-test'], null, { XBDMEV_TEST_PORT: env.XBDM_PORT, XBDMEV_UDP_TEST_PORT:String(discovery.address().port), XBDMEV_FIXTURE_DIR: isolated, PATH: process.env.SystemRoot });
    assert.deepEqual(lookups,['Lab Xbox','Missing!'].map(name=>[1,name.length,...Buffer.from(name)]));
    assert.deepEqual(JSON.parse(await readFile(join(profileDir,'profiles.json'),'utf8')),[fixture,{...fixture,Name:'Second fixture'}]);
    assert.deepEqual(await readFile(join(isolated,'export.png')),tiledCapture);
    const endOfSessionCheck = windowTraffic.findIndex(row => row.command === 'screenshot');
    const session = windowTraffic.slice(0,endOfSessionCheck+1);
    assert.ok(session.some(row => row.command === 'dirlist name="Hdd1:\\Reports"'));
    assert.ok(session.filter(row => row.command.startsWith('getfile name="Hdd1:\\Demo.bin"')).length >= 4);
    const mainSession=session.filter(row=>!row.command.startsWith('notify '));
    assert.equal(new Set(mainSession.map(row => row.connection)).size,1);
    assert.equal(windowTraffic.filter(row=>row.command.startsWith('notify ')).length,2);
    assert.equal(windowTraffic.filter(row=>row.command.startsWith('setmem ')).length,0,'locked or canceled writes must not reach the console');
    const offsets=commands.filter(c=>c.startsWith('getfile name="Usb0:\\resume.bin"')).map(c=>Number(/offset=(\S+)/.exec(c)[1]));
    assert.deepEqual(offsets,[0,32768,65536,0,32768,65536]);
    assert.equal(commands.filter(cmd => cmd.startsWith('dbgname name=')).length, 0);
  }
});
