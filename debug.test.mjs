import assert from 'node:assert/strict';
import {spawn} from 'node:child_process';
import {createServer} from 'node:net';
import {createInterface} from 'node:readline';
import {once} from 'node:events';
import {mkdir,mkdtemp,readFile} from 'node:fs/promises';
import {join,resolve} from 'node:path';
import test from 'node:test';

test('native memory and active debugger: wire protocol, undo, boundaries and disconnects',{timeout:60000},async t=>{
  await mkdir('.build',{recursive:true});
  const dir=await mkdtemp(resolve('.build/debug-test-'));
  const compiler=join(process.env.SystemRoot,'Microsoft.NET/Framework64/v4.0.30319/csc.exe');
  const compiled=spawn(compiler,['/nologo','/reference:System.Web.Extensions.dll',`/out:${join(dir,'DebugHarness.exe')}`,resolve('tests/DebugHarness.cs')],{windowsHide:true});
  let build='';compiled.stdout.on('data',d=>build+=d);compiled.stderr.on('data',d=>build+=d);
  assert.equal((await once(compiled,'close'))[0],0,build);
  const memory=Buffer.alloc(16384);for(let i=0;i<memory.length;i++)memory[i]=i%251;
  memory.set([0xde,0xad,0xbe,0xef],4094);
  const commands=[],sockets=new Set();let cap=1024,unmapped=false,malformed=false,dropWrite=false,connections=0,r0='0q0000000000000001';
  const server=createServer(socket=>{
    connections++;sockets.add(socket);socket.on('close',()=>sockets.delete(socket));socket.on('error',()=>{});
    socket.write('201- debugger fixture\r\n');
    createInterface({input:socket}).on('line',command=>{
      commands.push(command);
      let match;
      const rows=s=>socket.write('202- data\r\n'+s+'\r\n.\r\n');
      if((match=/^getmem addr=(0x[0-9a-f]+) length=(0x[0-9a-f]+)$/.exec(command))){
        const address=Number(match[1]),len=Math.min(Number(match[2]),cap),offset=address-0x82000000;
        let hex=memory.subarray(offset,offset+len).toString('hex');
        if(unmapped)hex='??'+hex.slice(2);if(malformed)hex='QZ';
        rows(hex.match(/.{1,128}/g)?.join('\r\n')??'');
      } else if((match=/^setmem addr=(0x[0-9a-f]+) data=([0-9A-F]+)$/.exec(command))){
        const data=Buffer.from(match[2],'hex');memory.set(data,Number(match[1])-0x82000000);
        if(dropWrite){socket.destroy();return;}socket.write(`200- set ${data.length} bytes\r\n`);
      } else if(command==='walkmem')rows('base=0x82000000 size=0x4000 protect=0x4');
      else if(command==='getcontext thread=0x00000001 control int fp')rows('msr=0x00009030\r\niar=0x82000000\r\nr0='+r0);
      else if((match=/^setcontext thread=0x00000001 r0=(0q[0-9a-fA-F]+)$/.exec(command))){r0=match[1];socket.write('200- OK\r\n');}
      else if(command==='isdebugger')socket.write('200- name="XbdmEV"\r\n');
      else if(command==='isstopped thread=0x00000001')socket.write('200- break addr=0x82000000\r\n');
      else if(/^(debugger |break |setcontext |continue |go$|stop$|magicboot )/.test(command))socket.write('200- OK\r\n');
      else socket.write('400- unsupported\r\n');
    });
  }).listen(0,'127.0.0.1');await once(server,'listening');
  const journal=join(dir,'journal.jsonl');
  const child=spawn(join(dir,'DebugHarness.exe'),[resolve('XbdmEV.exe'),String(server.address().port),journal],{windowsHide:true,stdio:['pipe','pipe','pipe']});
  let stderr='';child.stderr.on('data',d=>stderr+=d);const lines=createInterface({input:child.stdout});
  t.after(()=>{child.kill();for(const socket of sockets)socket.destroy();server.close();});
  const call=async(mode,name,args={})=>{const pending=once(lines,'line');child.stdin.write(JSON.stringify({mode,name,args})+'\n');return JSON.parse((await pending)[0]);};
  const good=async(mode,name,args)=>{const r=await call(mode,name,args);assert.equal(r.ok,true,JSON.stringify(r));return r.result;};
  const bad=async(mode,name,args,pattern)=>{const r=await call(mode,name,args);assert.equal(r.ok,false,JSON.stringify(r));assert.match(r.error,pattern);};
  await bad('edit','write_memory',{address:'0x82000000',data:'AB'},/Advanced/);assert.equal(commands.length,0);
  cap=63;let page=await good('inspect','memory',{address:'0x82000000',length:256});assert.equal(page.hex,memory.subarray(0,256).toString('hex').toUpperCase());assert.equal(connections,1);cap=1024;
  let result=await good('inspect','memory_search',{address:'0x82000000',length:8192,pattern:'DE AD BE EF'});assert.deepEqual(result.matches,['0x82000FFE']);
  unmapped=true;page=await good('inspect','memory',{address:'0x82000000',length:8});assert.ok(page.hex.startsWith('??'));unmapped=false;
  const count=commands.length;await bad('inspect','memory',{address:'0xffffffff',length:2},/address space/);assert.equal(commands.length,count);
  await good('unlock');const before=Buffer.from(memory.subarray(32,160));
  await good('edit','write_memory',{address:'0x82000020',data:'AA'.repeat(128)});assert.deepEqual(memory.subarray(32,160),Buffer.alloc(128,0xaa));
  let records=(await readFile(journal,'utf8')).trim().split('\n').map(JSON.parse);assert.equal(records[0].before,before.toString('hex').toUpperCase());
  await good('edit','undo_memory');assert.deepEqual(memory.subarray(32,160),before);
  await bad('edit','undo_memory',{},/No memory writes/);
  await good('edit','write_memory',{address:'0x82000020',data:'AA'});memory[32]=0xbb;
  const beforeConflict=commands.filter(c=>c.startsWith('setmem')).length;await bad('edit','undo_memory',{},/changed since/);assert.equal(commands.filter(c=>c.startsWith('setmem')).length,beforeConflict);
  await bad('edit','code_breakpoint',{address:'0x82000001'},/aligned/);
  await bad('edit','data_breakpoint',{address:'0x82000007',kind:'write',size:2},/8-byte/);
  for(const name of ['attach_debugger','detach_debugger','pause_title','continue_title'])await good('edit',name);
  await good('edit','code_breakpoint',{address:'0x82000000'});await good('edit','clear_code_breakpoint',{address:'0x82000000'});
  await good('edit','data_breakpoint',{address:'0x82000000',kind:'write',size:4});await good('edit','clear_data_breakpoint',{address:'0x82000000',kind:'write',size:4});
  await good('edit','set_register',{thread:'1',register:'r0',value:'0q0000000000000012'});
  await good('edit','step_thread',{thread:'1'});assert.deepEqual(commands.slice(-3),['setcontext thread=0x00000001 msr=0x00009430','continue thread=0x00000001','go']);
  await good('edit','launch_title',{path:'Hdd1:\\Demo\\default.xex'});assert.equal(commands.at(-1),'magicboot title="Hdd1:\\Demo\\default.xex" directory="Hdd1:\\Demo\\"');
  await bad('edit','undo_memory',{},/No memory writes/);
  const beforeDrop=commands.filter(c=>c.startsWith('setmem')).length;dropWrite=true;
  await bad('edit','write_memory',{address:'0x82000020',data:'CC'},/disconnected/);dropWrite=false;
  assert.equal(commands.filter(c=>c.startsWith('setmem')).length,beforeDrop+1,'ambiguous writes must never replay');
  await bad('edit','write_memory',{address:'0x82000020',data:'DD'},/Advanced/);
  await good('unlock');await bad('edit','undo_memory',{},/No memory writes/);
  malformed=true;await bad('inspect','memory',{address:'0x82000000',length:2},/Invalid memory byte/);malformed=false;
  await good('disconnect');child.stdin.end();assert.equal((await once(child,'close'))[0],0,stderr);
});
