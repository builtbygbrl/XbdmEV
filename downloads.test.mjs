import assert from 'node:assert/strict';
import { spawn } from 'node:child_process';
import { once } from 'node:events';
import { mkdtemp, readFile, readdir, rm, writeFile } from 'node:fs/promises';
import { createServer } from 'node:net';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import { createInterface } from 'node:readline';
import test from 'node:test';
import { fileURLToPath } from 'node:url';

test('compiled native download uses a persistent read-only connection, verifies bytes and confines folder entries', {timeout:30000}, async t => {
  const exe = fileURLToPath(new URL('./XbdmEV.exe',import.meta.url));
  const work = await mkdtemp(join(tmpdir(),'XbdmEV-test-'));
  t.after(() => rm(work,{recursive:true,force:true}));
  const data = Buffer.alloc(70000);
  for (let i=0;i<data.length;i++) data[i] = i % 251;
  let connections = 0, badEntry = false, corrupt = false, reads = 0;
  const server = createServer(socket => {
    connections++;
    socket.on('error',()=>{});
    socket.write('201- connected\r\n');
    createInterface({input:socket}).on('line',command => {
      if (command === 'dirlist name="Usb0:\\test"') {
        socket.write('202- listing\r\nname="' + (badEntry ? '..\\outside' : 'nested') + '" directory\r\n.\r\n');
      } else if (command === 'dirlist name="Usb0:\\test\\nested"') socket.write('202- listing\r\nname="blob"\r\n.\r\n');
      else if (command.startsWith('getfileattributes ')) socket.write('200- sizehi=0 sizelo=' + data.length + '\r\n');
      else if (command.startsWith('getfile ')) {
        const [,pos,len] = /offset=(\w+) size=(\w+)$/.exec(command);
        const offset = Number(pos), size = Number(len), header = Buffer.alloc(4);
        header.writeUInt32BE(size);
        const payload = Buffer.from(data.subarray(offset,offset+size));
        if (corrupt && ++reads > 3) payload[0] ^= 1;
        socket.write(Buffer.concat([Buffer.from('203- binary\r\n'),header,payload]));
      } else socket.end('400- unexpected command\r\n');
    });
  });
  server.listen(0,'127.0.0.1'); await once(server,'listening');
  t.after(()=>server.close());
  function run(remote,target,...flags) {
    return new Promise((resolve,reject) => {
      const proc = spawn(exe,['download','127.0.0.1',String(server.address().port),remote,target,...flags],{windowsHide:true});
      let error = '';
      proc.stderr.on('data',data => { error += data; });
      proc.on('error',reject);
      proc.on('close',code => code === 0 ? resolve() : reject(new Error(error || 'exit '+code)));
    });
  }
  const dest = join(work,'copy');
  await run('Usb0:\\test',dest,'--folder');
  assert.deepEqual(await readFile(join(dest,'nested','blob')),data);
  assert.equal(connections,1);
  await run('Usb0:\\test',dest,'--folder');
  const old = join(work,'old');
  await writeFile(old,'keep me');
  await assert.rejects(run('Usb0:\\file',old),/already present/);
  assert.equal(await readFile(old,'utf8'),'keep me');
  badEntry = true;
  await assert.rejects(run('Usb0:\\test',dest,'--folder'),/filename/);
  corrupt = true;
  await assert.rejects(run('Usb0:\\file',join(work,'corrupt')),/Verification failed/);
  assert.deepEqual((await readdir(work)).sort(),['copy','old']);
});
