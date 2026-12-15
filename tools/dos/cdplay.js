// Código fuente de CDPLAY.COM, el reproductor de CD de audio que el emulador copia a C:\DOS (DosTools.cs).
// Es un .COM de 8086 (ORG 100h) escrito con un mini ensamblador de etiquetas en dos pasadas, para no depender
// de NASM ni de otro ensamblador. Regenerarlo: node tools/dos/cdplay.js  (escribe src/Emu.Machine/Dos/CDPLAY.COM)
const fs = require('fs');

const L = name => ({ label: name });               // definición de etiqueta
const r8 = name => ({ rel8: name });                // salto corto
const r16 = name => ({ rel16: name });              // call/jmp cercano
const a16 = (name, add = 0) => ({ abs: name, add }); // dirección absoluta de 16 bits
const B = (...b) => b;

// Texto en la página de códigos 437 de DOS, terminado en '$'
const cp437 = { 'á': 0xA0, 'é': 0x82, 'í': 0xA1, 'ó': 0xA2, 'ú': 0xA3, 'ñ': 0xA4, 'Ñ': 0xA5, '¿': 0xA8, '¡': 0xAD };
const S = text => [...text.replace(/\n/g, '\r\n') + '$'].map(ch => cp437[ch] ?? ch.charCodeAt(0));

const prog = [
  // ¿Está MSCDEX? INT 2Fh AX=1500h: BX = número de unidades de CD, CX = la primera
  B(0xB8, 0x00, 0x15), B(0x31, 0xDB), B(0xCD, 0x2F),
  B(0x85, 0xDB), B(0x75), r8('have'),
  B(0xBA), a16('msgNoCd'), B(0xE9), r16('print'),
  L('have'),
  B(0x89, 0x0E), a16('drv'),                       // mov [drv],cx
  B(0xBE, 0x81, 0x00),                             // mov si,81h (línea de órdenes)
  L('skip'),
  B(0xAC), B(0x3C, 0x20), B(0x74), r8('skip'),     // salta espacios
  B(0x3C, 0x0D), B(0x74), r8('play'),              // sin argumento: pista 1
  B(0x88, 0xC4), B(0x80, 0xCC, 0x20),              // ah = al en minúscula
  B(0x80, 0xFC, 0x73), B(0x74), r8('stop'),        // 's': parar
  B(0xB2, 0x00),                                   // dl = 0
  L('num'),
  B(0x2C, 0x30), B(0x3C, 0x09), B(0x77), r8('usage'),
  B(0x86, 0xC2),                                   // xchg al,dl
  B(0xB4, 0x0A), B(0xF6, 0xE4),                    // ax = al * 10
  B(0x00, 0xC2),                                   // dl += al
  B(0xAC), B(0x3C, 0x0D), B(0x74), r8('gotnum'),
  B(0x3C, 0x20), B(0x75), r8('num'),
  L('gotnum'),
  B(0x84, 0xD2), B(0x74), r8('usage'),             // pista 0: no vale
  B(0x88, 0x16), a16('trk'),                       // mov [trk],dl
  L('play'),
  // IOCTL de entrada 0Bh: dónde empieza la pista
  B(0xA0), a16('trk'), B(0xA2), a16('cbTrk'),
  B(0xC6, 0x06), a16('rq', 2), B(0x03),
  B(0xC7, 0x06), a16('rq', 14), a16('cb'),
  B(0x8C, 0x0E), a16('rq', 16),                    // mov [rq+16],cs
  B(0xC7, 0x06), a16('rq', 18), B(0x07, 0x00),
  B(0xE8), r16('request'),
  B(0xF6, 0x06), a16('rq', 4), B(0x80), B(0x75), r8('noTrack'),
  // Orden 84h: tocar en Red Book desde el principio de la pista hasta el final del disco
  B(0xC6, 0x06), a16('rq', 2), B(0x84),
  B(0xC6, 0x06), a16('rq', 13), B(0x01),
  B(0xA1), a16('cb', 2), B(0xA3), a16('rq', 14),
  B(0xA1), a16('cb', 4), B(0xA3), a16('rq', 16),
  B(0xB8, 0xFF, 0xFF), B(0xA3), a16('rq', 18), B(0xA3), a16('rq', 20),
  B(0xE8), r16('request'),
  B(0xF6, 0x06), a16('rq', 4), B(0x80), B(0x75), r8('playErr'),
  B(0xBA), a16('msgPlay'), B(0xEB), r8('print'),
  L('stop'),
  // Orden 85h dos veces: la primera pausa, la segunda olvida la posición
  B(0xC6, 0x06), a16('rq', 2), B(0x85),
  B(0xE8), r16('request'), B(0xE8), r16('request'),
  B(0xBA), a16('msgStop'), B(0xEB), r8('print'),
  L('usage'), B(0xBA), a16('msgUsage'), B(0xEB), r8('print'),
  L('noTrack'), B(0xBA), a16('msgNoTrack'), B(0xEB), r8('print'),
  L('playErr'), B(0xBA), a16('msgErr'),
  L('print'),
  B(0xB4, 0x09), B(0xCD, 0x21), B(0xB8, 0x00, 0x4C), B(0xCD, 0x21),
  L('request'),
  // INT 2Fh AX=1510h: petición al controlador de la unidad CX, cabecera en ES:BX
  B(0xC7, 0x06), a16('rq', 3), B(0x00, 0x00),
  B(0xB8, 0x10, 0x15), B(0x8B, 0x0E), a16('drv'),
  B(0x0E, 0x07),                                   // push cs / pop es
  B(0xBB), a16('rq'), B(0xCD, 0x2F), B(0xC3),
  // Datos
  L('drv'), B(0, 0),
  L('trk'), B(1),
  L('rq'), B(26, ...new Array(25).fill(0)),
  L('cb'), B(0x0B), L('cbTrk'), B(0, 0, 0, 0, 0, 0),
  L('msgNoCd'), S('No hay ninguna unidad de CD-ROM (MSCDEX).\n'),
  L('msgPlay'), S('Tocando el CD.\n'),
  L('msgStop'), S('CD parado.\n'),
  L('msgNoTrack'), S('Esa pista no está en el CD (¿hay un disco en la unidad?).\n'),
  L('msgErr'), S('La unidad no ha podido tocar la pista (¿es de datos?).\n'),
  L('msgUsage'), S('CDPLAY: toca un CD de audio en la unidad de CD-ROM.\n' +
    '  CDPLAY       toca desde la pista 1 hasta el final\n' +
    '  CDPLAY n     toca desde la pista n hasta el final\n' +
    '  CDPLAY S     para la música\n'),
];

function assemble() {
  const labels = {};
  const size = it => Array.isArray(it) ? it.length : it.label ? 0 : it.rel8 ? 1 : 2;
  let pc = 0x100;
  for (const it of prog) { if (it.label) labels[it.label] = pc; pc += size(it); }
  const out = [];
  pc = 0x100;
  for (const it of prog) {
    const here = pc + size(it);
    const at = n => { if (!(n in labels)) throw new Error('Falta la etiqueta ' + n); return labels[n]; };
    if (Array.isArray(it)) out.push(...it);
    else if (it.rel8) {
      const d = at(it.rel8) - here;
      if (d < -128 || d > 127) throw new Error('Salto corto fuera de rango a ' + it.rel8);
      out.push(d & 0xFF);
    } else if (it.rel16) { const d = (at(it.rel16) - here) & 0xFFFF; out.push(d & 0xFF, d >> 8); }
    else if (it.abs) { const v = at(it.abs) + it.add; out.push(v & 0xFF, v >> 8); }
    pc = here;
  }
  return Buffer.from(out);
}

const bin = assemble();
const output = process.argv[2] ?? require('path').join(__dirname, '..', '..', 'src', 'Emu.Machine', 'Dos', 'CDPLAY.COM');
fs.writeFileSync(output, bin);
console.log(output, bin.length, 'bytes');
