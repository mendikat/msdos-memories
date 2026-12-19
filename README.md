# MS-DOS Memories

Emulador de PC en C# (.NET 10 + WPF) que arranca el MS-DOS original desde imágenes de disco (probado con 3.31, 4.01, 5.0 y 6.22).

**MS-DOS no se incluye.** Tiene derechos de autor: tienes que aportar tus propias imágenes de disco o disquetes
(ver [Otras versiones e idiomas](#otras-versiones-e-idiomas-winworld)). Lo mismo vale para Windows 3.x y cualquier
otro programa que ejecutes en el emulador.

## En qué se diferencia de DOSBox

DOSBox no ejecuta MS-DOS: lleva dentro su propio DOS, escrito en C++, que imita lo que esperan los juegos. Arrancas,
montas carpetas con `MOUNT` y lanzas el juego. Es rápido y cómodo, pero ese DOS no es MS-DOS.

**MS-DOS Memories arranca el MS-DOS de verdad** desde una imagen de disco, como un PC de la época: `CONFIG.SYS`,
`AUTOEXEC.BAT`, `COMMAND.COM`, HIMEM, EMM386, SMARTDRV, `KEYB SP` o Windows 3.x funcionan como en una máquina real. Lo que
el emulador hace por su cuenta es el hardware y el BIOS, más lo que en un PC habría que instalar aparte (el controlador del
ratón, MSCDEX, la red IPX y las carpetas de Windows vistas como unidades), sin cargar nada en DOS.

| | MS-DOS Memories | DOSBox |
|---|---|---|
| Sistema operativo | El MS-DOS original (3.31, 4.01, 5.0, 6.22) | Un DOS propio integrado |
| Configuración | Ventana con menús y un perfil por versión de DOS | `dosbox.conf` y órdenes `MOUNT` (algunas variantes tienen menús) |
| Instantáneas | Guardar y cargar el estado exacto de la máquina | No en el DOSBox original; sí en DOSBox-X |
| Extras | 4DOS integrado, copiar y pegar texto, `CDPLAY`, SoundFont propia, instalar DOS y Windows desde disquetes | Según la variante (Staging, X) |
| Plataforma | Windows (C#, .NET 10, WPF) | Windows, macOS, Linux y otras |
| Madurez | Proyecto joven, probado con pocos juegos | Más de 20 años y miles de juegos probados |

En resumen: DOSBox busca que el juego arranque cuanto antes en cualquier sistema; MS-DOS Memories recrea un PC con MS-DOS
de verdad, manejado desde una interfaz de Windows. Puedes unirte a una partida IPX de DOSBox, y él a una tuya.

## Qué ofrece

**La máquina**

- CPU 8086/80186, 386 y 486DX con coprocesador matemático; modo protegido, paginación y V86. Pasa el 100 % de las
  pruebas SingleStepTests del 8088 (3.007.000 casos) y 1.758.680 de 1.758.699 de las del 386 en modo real.
- MS-DOS 3.31, 4.01, 5.0 y 6.22 llegan al prompt; HIMEM, `DOS=HIGH`, SMARTDRV y EMM386 (UMB y EMS) funcionan.
- Windows 3.x y Windows for Workgroups 3.11 en modo 386 mejorado.
- La velocidad se ajusta con un deslizador para los juegos que van demasiado rápidos, y hay avance rápido.

**Discos y unidades**

- Imágenes de disco duro y de disquete. Los cambios van a un overlay y la imagen original no se modifica.
- Discos de más de 504 MB (INT 13h extendido).
- Carpetas de Windows y archivos `.zip`, `.7z` o `.rar` montados como unidades de DOS, sin instalar nada en DOS.
- CD-ROM con imágenes ISO y CUE/BIN, con música de CD. `CDPLAY.COM` toca CD de audio desde la línea de órdenes.
- Instalación de MS-DOS desde los disquetes originales (los `.7z` de WinWorld) en un disco nuevo, y de Windows 3.x.

**Vídeo**

- VGA con memoria planar real: modos de IBM, Mode X y programación directa de los registros.
- SVGA VESA y un S3 Trio64 con aceleración 2D y VBE 2.0 (15, 16 y 32 bits).
- CGA, Tandy 1000 y Hercules con sus propios registros, no como una VGA recortada.
- Pantalla completa, filtros de imagen (nítido, nítido uniforme, suavizado y monitor CRT) y colores del texto a elegir.

**Sonido**

- Altavoz del PC, AdLib (OPL2) y OPL3.
- Sound Blaster 2.0, Pro 2 y 16, con ADPCM de Creative.
- Gravis Ultrasound.
- MPU-401 por el MIDI de Windows o por un sintetizador propio con SoundFont (`.sf2`).
- Sonido de tres voces de la Tandy.
- Covox y Disney Sound Source en el puerto paralelo.

**Entrada, puertos y red**

- Ratón de DOS (INT 33h), ratón PS/2 y ratón serie.
- Joystick con mandos de Xbox, que también pueden hacer de teclado.
- COM1 y COM2 con módem Hayes por TCP (para BBS de telnet) y null-modem por TCP.
- LPT1 con impresora que guarda en PDF.
- Partidas en red IPX, compatibles con IPXNET de DOSBox.

**Comodidades**

- Instantáneas con miniatura, más un guardado y una carga rápidos.
- Copiar el texto de la pantalla y pegar tecleando.
- Capturas PNG, grabación de sonido (WAV) y de vídeo (AVI).
- 4DOS (completa nombres con Tab y guarda el historial) activado por defecto.
- Un perfil por versión de DOS.
- Interfaz en español (por defecto) o en inglés.

## Galería

Pulsa una imagen para verla a tamaño completo.

<table>
  <tr>
    <td align="center" width="50%">
      <a href="docs/screenshoot/arranque.png"><img src="docs/screenshoot/arranque.png" alt="Arranque de MS-DOS 6.22" width="420"></a><br>
      <sub>Arranque de MS-DOS 6.22</sub>
    </td>
    <td align="center" width="50%">
      <a href="docs/screenshoot/windows-3x.png"><img src="docs/screenshoot/windows-3x.png" alt="Windows 3.x en español" width="420"></a><br>
      <sub>Windows 3.x en español</sub>
    </td>
  </tr>
  <tr>
    <td align="center" width="50%">
      <a href="docs/screenshoot/prince-of-persia.png"><img src="docs/screenshoot/prince-of-persia.png" alt="Prince of Persia" width="420"></a><br>
      <sub>Prince of Persia</sub>
    </td>
    <td align="center" width="50%">
      <a href="docs/screenshoot/basic.png"><img src="docs/screenshoot/basic.png" alt="Un programa en BASIC" width="420"></a><br>
      <sub>Un programa en BASIC</sub>
    </td>
  </tr>
  <tr>
    <td align="center" width="50%">
      <a href="docs/screenshoot/menu-version.png"><img src="docs/screenshoot/menu-version.png" alt="Menú Versión: un perfil por cada MS-DOS" width="420"></a><br>
      <sub>Menú Versión: un perfil por cada MS-DOS</sub>
    </td>
    <td align="center" width="50%">
      <a href="docs/screenshoot/menu-sonido.png"><img src="docs/screenshoot/menu-sonido.png" alt="Menú Sonido: Sound Blaster, AdLib, MIDI…" width="420"></a><br>
      <sub>Menú Sonido: Sound Blaster, AdLib, MIDI…</sub>
    </td>
  </tr>
  <tr>
    <td align="center" width="50%">
      <a href="docs/screenshoot/teclado-y-atajos.png"><img src="docs/screenshoot/teclado-y-atajos.png" alt="Teclado y atajos" width="420"></a><br>
      <sub>Teclado y atajos</sub>
    </td>
    <td align="center" width="50%">
      <a href="docs/screenshoot/configuracion.png"><img src="docs/screenshoot/configuracion.png" alt="Configuración de la máquina" width="420"></a><br>
      <sub>Configuración de la máquina</sub>
    </td>
  </tr>
</table>

## SVGA (VESA)

El BIOS incluye VBE 1.2 con 2 MB de memoria de vídeo: modos de 256 colores 100h (640×400), 101h (640×480),
103h (800×600) y 105h (1024×768), ventana de 64 KB en A0000h con cambio de banco (4F05h o llamada lejana a
WinFuncPtr), longitud de línea (4F06h), inicio de imagen (4F07h) y paleta (4F09h). Sin búfer lineal.
Verificado con un juego de DIV Games Studio en 640×480.

### S3 Trio64

**Pantalla → Tarjeta de vídeo → S3 Trio64** (necesita un 386 o superior) emula un chip concreto, el que reconocen
los controladores de Windows 3.x y muchos programas de DOS:

- Registros extendidos del CRTC y del secuenciador con sus bloqueos (CR38/CR39, SR08), identificación
  (CR2D/CR2E = 8811h, CR30 = E1h), 2 MB (CR36), cambio de banco (CR35/CR51/CR6A), inicio de imagen y longitud de
  línea extendidos, cursor por hardware (CR45-CR4F), búfer lineal en E0000000h y MMIO.
- Motor gráfico compatible 8514/A (puertos xxE8h): líneas, rectángulos, BitBlt, patrones, transferencias
  PIX_TRANS (monocromo y color), ROP, máscara de escritura y recorte.
- VBE 2.0: modos de 256 colores, 15, 16 y 32 bits (100h-107h, 110h-117h) con búfer lineal.
- La ROM de vídeo lleva la firma «S3 86C764».

Aún no se ha probado con el controlador de Windows 3.x.

## CGA, Tandy y Hercules

**Pantalla → Tarjeta de vídeo.** Estas tres no son una VGA recortada: tienen sus registros (6845 y los puertos de modo y
color) y la imagen sale de ellos, así que funcionan los juegos que cambian de paleta o de modo sin pasar por el BIOS.

- **CGA:** modos 0-6, registros 3D8h y 3D9h, y el texto de 16 colores en 160×100.
- **Tandy 1000:** además, 160×200 y 320×200 en 16 colores y 640×200 en 4 (modos 8, 9 y 0Ah, los de la PCjr), paleta
  (3DAh/3DEh), 128 KB de vídeo aparte en páginas (3DFh) y el **sonido de tres voces** y ruido (SN76489 en C0h). Los
  juegos la reconocen por los bytes de identificación del BIOS. Ese sonido ocupa los puertos del DMA de 16 bits, por lo
  que con ella la Sound Blaster 16 funciona como una Pro 2. Los juegos de PCjr que usan sus modos por el BIOS también
  valen; los que programan directamente los registros propios de la PCjr, no.
- **Hercules:** texto monocromo de 720×350 (subrayado, intenso e inverso) y gráficos de 720×348 con sus dos páginas. Usa
  los colores elegidos en **Pantalla → Colores del texto**: para un monitor de fósforo verde o ámbar, basta con escogerlo.

## Pantalla completa

**F11** o **Alt+Intro** (como en DOSBox) entran y salen; también el botón **Salir** de la barra que aparece al
entrar y al llevar el ratón al borde de arriba. La imagen ocupa todo el monitor sin margen ni marco: estirada hasta
los bordes (por defecto) o con su proporción 4:3, según **Pantalla → Imagen en pantalla completa**.

## Colores del texto

**Pantalla → Colores del texto** cambia el fondo y el color del texto normal de DOS: combinaciones (fósforo verde,
ámbar, blanco sobre azul, papel…) o cada color por separado. Solo se sustituyen el negro (color 0) y el gris claro
(color 7) del modo texto, así que los programas en color y los modos gráficos se ven como siempre. Se guarda en
`config.json` (`display.textBackground` y `display.textForeground`, como `#RRGGBB`) y se aplica al momento.

## Filtros, capturas y grabación

- **Pantalla → Filtro de imagen:** *Nítido* (píxeles tal cual), *Nítido uniforme* (amplía a un múltiplo entero y
  suaviza solo el último paso: todos los píxeles del mismo tamaño sin bordes de sierra), *Suavizado* y *Monitor CRT*
  (líneas de barrido y viñeta; sin curvatura).
- **Ctrl+Alt+F6** (o el botón **Captura**) guarda la pantalla en PNG en `ImágenesMS-DOS Memories`.
- **Ctrl+Alt+F7** (o **Sonido → Grabar el sonido**) graba lo que suena en WAV de 16 bits estéreo en `MúsicaMS-DOS Memories`.
- **Ctrl+Alt+F8** (o el botón **Grabar**) graba vídeo AVI (MJPEG a 30 fps con el sonido en PCM) en
  `VídeosMS-DOS Memories`. Al pasar de 1 GB sigue en otro fichero («parte 2»…). Se reproduce con el reproductor de
  Windows, VLC o cualquier editor.

## Discos grandes y CD-ROM

- **INT 13h extendido** (41h-48h, direccionamiento LBA): discos de más de 504 MB, sin el límite de CHS.
- **CD-ROM:** menú **Unidades → Instalar una unidad de CD-ROM** e **Insertar una imagen...** (ISO 9660). MSCDEX
  está emulado (INT 2Fh AX=15xxh y un controlador «MSCD001» en la ROM), así que no hace falta cargar nada en
  CONFIG.SYS ni AUTOEXEC.BAT.
- **Música de CD:** con una imagen `.cue` (y sus `.bin` o `.wav`) suenan las pistas de audio: el juego puede reproducir,
  parar, seguir, cambiar el volumen y saber por dónde va. Si se elige un `.bin` que tiene al lado su `.cue`, se usa la
  `.cue`. Las pistas en MP3, OGG o FLAC no se admiten: hay que pasarlas a WAV (44,1 kHz, 16 bits, estéreo).
- **CDPLAY:** un CD solo de música no tiene ficheros (`DIR` no muestra nada). Para oírlo sin un juego, el emulador
  copia `CDPLAY.COM` a `C:\DOS` (o a `C:\`) cuando el CD-ROM está instalado: `CDPLAY` toca desde la pista 1,
  `CDPLAY 3` desde la 3 y `CDPLAY S` para. Su fuente está en `tools/dos/cdplay.js`.

## Copiar y pegar

- **Ctrl+Mayús+arrastrar** con el ratón selecciona un rectángulo de la pantalla de texto; **Ctrl+Mayús+C** lo copia
  (con todo el texto si no hay selección; en modo gráfico copia la imagen).
- **Ctrl+Mayús+V** teclea el portapapeles en DOS, convertido a la página 437. **Edición → Detener el pegado** lo corta.
- También en el menú **Edición**.

## Instantáneas

**Máquina → Instantáneas** guarda el estado completo de la máquina (CPU, memoria, dispositivos, sonido, eventos
programados, ficheros abiertos) en `%APPDATA%\MsDosMemories\snapshots\*.mdmsnap` y lo recupera en el punto exacto.

- Incluyen los sectores cambiados del overlay de C: y A:, así que al cargarla el disco vuelve a como estaba. Antes, el
  overlay actual se copia como `*.overlay.antes-de-instantanea`.
- Las carpetas del anfitrión y la ISO del CD se vuelven a montar, pero su contenido no se guarda.
- Solo se cargan con la misma compilación del emulador que las guardó.
- Al pasar el ratón por una instantánea del menú se ve su miniatura.
- **Ctrl+Alt+F5** guarda una instantánea rápida (una por versión, que se sobrescribe) y **Ctrl+Alt+F9** vuelve a ella
  sin preguntar.
- Las conexiones del módem y del null-modem no se guardan: al cargar, la línea está colgada. La red IPX se vuelve a
  conectar sola.

## Velocidad

- **Siempre a tiempo real:** si el ordenador no llega a los ciclos configurados, la CPU emulada ejecuta menos
  instrucciones, pero el reloj, los temporizadores y el sonido siguen a su ritmo, así que el juego no va a cámara lenta
  (como mucho bajan los fotogramas por segundo). La barra de estado lo indica con «CPU al N % de lo configurado».
- **Deslizador de velocidad** (barra de herramientas o **Máquina → Velocidad**): frena la CPU del 100 % al 0 % para los
  juegos que van demasiado rápidos; el reloj y el sonido no cambian. **Ctrl+Alt+F2** y **Ctrl+Alt+F3** bajan y suben de
  10 en 10, y **Ctrl+Alt+F1** vuelve al 100 %.
- **Avance rápido:** mientras se mantiene **Ctrl+Alt+F10**, la máquina entera va tan deprisa como dé el ordenador, sin
  sonido. Sirve para saltar esperas e introducciones.

## Sonido

Todo el audio se genera en el hilo de emulación sincronizado con el tiempo emulado: cada dispositivo pide al mezclador
que genere las muestras pendientes justo antes de cambiar su estado, así cada muestra sale con el estado que tenía en
su instante (también el PWM del altavoz y los sonidos digitalizados por el DAC directo).

- **Altavoz:** canal 2 del 8254 y puerto 61h. Cada muestra es la fracción exacta de tiempo en alto (fórmula cerrada
  por modo del 8254), y los cambios a mitad de muestra se reparten con precisión, así que las notas y las voces
  digitalizadas por PWM suenan limpias. Paso bajo suave (~9 kHz, el cono) y filtro de continua (el condensador).
- **AdLib (OPL2):** 9 canales FM de 2 operadores, 4 formas de onda, ADSR, KSL/KSR, trémolo, vibrato, realimentación y
  modo rítmico. Los temporizadores siguen el reloj emulado, que es lo que usan los juegos para detectarla.
- **OPL3:** con la Sound Blaster Pro 2 o la 16 el chip FM es un OPL3 (18 canales, 8 formas de onda, estéreo, canales
  de 4 operadores). Mientras el programa no activa el modo OPL3 se comporta como un OPL2.
- **Sound Blaster** (220h, IRQ 7, DMA 1; la 16 usa además el DMA alto 5), con el modelo a elegir en el menú **Sonido**:
  - **2.0** (DSP 2.01): 8 bits mono, DAC directo, DMA de un bloque y autoinicializado, alta velocidad.
  - **Pro 2** (DSP 3.02): además estéreo de 8 bits y mezclador CT1345.
  - **16** (DSP 4.05, por defecto): 8 y 16 bits, mono o estéreo, DMA de 16 bits y mezclador CT1745.

  Remuestreo con interpolación lineal y paso bajo como el filtro de salida de la tarjeta. En todos los modelos se
  decodifica el ADPCM de Creative (4, 2,6 y 2 bits), que algunos juegos usan para las voces. No se emula la grabación.
  `SET BLASTER` (con la 16, `A220 I7 D1 H5 P330 T6`) se añade a AUTOEXEC.BAT en
  el overlay; se desactiva en Configuración.
- **MPU-401** (330h, modo UART): la música General MIDI sale por un dispositivo MIDI de Windows (por defecto el
  asignador, normalmente Microsoft GS Wavetable Synth), que se elige en **Sonido → MIDI**.
- **MIDI con SoundFont:** en **Sonido → MIDI → Elegir una SoundFont (.sf2)** se usa el sintetizador propio en lugar del de
  Windows: 128 voces, envolventes, filtro, vibrato, reverberación y coro, y reinicios GM, GS y XG. Va al mezclador, así que
  sale en las grabaciones de sonido y vídeo. El fichero `.sf2` no viene con el emulador: hay bancos General MIDI
  gratuitos. No se admiten los `.sf3` (comprimidos) ni los moduladores propios del banco.
- **Gravis Ultrasound:** GF1 con 32 voces, 1 MB de DRAM, rampas de volumen, bucles, IRQ, DMA y temporizadores.
  Desactivada por defecto; se activa en **Sonido → Gravis Ultrasound** (puerto 240h, IRQ 5, DMA 3 por defecto, sin
  chocar con la Sound Blaster). Añade `SET ULTRASND=240,3,3,5,5` a AUTOEXEC.BAT en el overlay.
- **Bus ISA:** cada acceso a un puerto adelanta el reloj emulado ~1 µs, como en un PC real; los programas cuentan con
  ello en sus bucles de espera (por ejemplo, Prince of Persia al detectar la AdLib).
- Menú **Sonido** (o el botón de la barra): silencio y volumen.

## Ratón

MS-DOS 6.22 no trae MOUSE.COM, así que el BIOS incluye un controlador INT 33h (funciones 00h-2Ah habituales,
rutina de eventos por IRQ12). DOS apunta INT 33h a un IRET al arrancar; el BIOS lo recupera en cada tic, salvo que
el usuario haya cargado su propio controlador. El cursor de DOS se dibuja encima de la imagen (sin tocar la memoria
de vídeo) y el de Windows se oculta sobre la pantalla mientras DOS lo usa.

Para probarlo: abre `EDIT` o `QBASIC`, mueve el ratón sobre la pantalla (aparece el bloque del cursor de DOS) y
haz clic en los menús o arrastra para seleccionar texto.

También hay un ratón PS/2 en el puerto auxiliar del 8042 (IRQ12) con la interfaz del BIOS INT 15h C2h: es el que
usa Windows 3.x con el controlador "Microsoft o IBM PS/2". Como los paquetes PS/2 son relativos, el puntero del
programa se realinea con el del anfitrión llevándolo contra los bordes de la pantalla. Si Windows se instaló sin
ratón, cámbialo desde DOS con `C:\WINDOWS\SETUP` (`INSTALAR` en la versión española).

## Joystick y mandos

El puerto de juegos (201h) está instalado por defecto (**Puertos → Joystick**) y lo manejan los mandos de Xbox o
compatibles XInput: el stick izquierdo del primer mando es el joystick A, el derecho el joystick B y A, B, X, Y son
los botones 1-4; un segundo mando hace de joystick B. El BIOS también responde a INT 15h AH=84h.

**Puertos → Joystick → Asignar teclas a los botones del mando** convierte cualquier botón en una tecla del PC
(por defecto la cruceta son los cursores, Start es Intro y Back es Esc), para jugar con el mando a juegos de teclado.

## Puertos serie y paralelo

**Puertos → COM1 / COM2** (3F8h IRQ 4 y 2F8h IRQ 3, UART 16550A con FIFO). En cada uno se conecta:

- **Ratón serie** Microsoft de 2 botones, para MOUSE.COM, CTMOUSE o Windows 3.x con el controlador
  «Microsoft Mouse (serie)». Solo puede haber uno.
- **Módem Hayes por TCP** (COM2 por defecto): `ATDT bbs.ejemplo.com:23` (o `ATDT192168001002`, IP en 12 cifras)
  conecta con una BBS de telnet; con un puerto de escucha recibe llamadas (RING, `ATA` o `ATS0=1`). Admite
  `+++`, `ATH`, `ATO`, `ATZ`, `ATE`, `ATV`, registros S y colgar con DTR. No negocia telnet: algunas BBS
  muestran unos caracteres de más al conectar.
- **Null-modem por TCP:** dos emuladores (o un emulador y otro programa) unidos como con un cable cruzado; uno escucha
  en un puerto y el otro se conecta a `servidor:puerto`. Sirve para jugar en red a juegos de dos jugadores por cable
  serie o para pasar ficheros con Interlnk o Norton Commander.

**Puertos → LPT1** (378h):

- **Impresora:** lo que imprime DOS se guarda, a los 3 segundos de terminar, en `Documentos\MS-DOS Memories\Impresiones`
  como PDF (texto Courier en A4), texto o los bytes tal cual. Se quitan los códigos ESC/P y se convierte la página 437;
  los gráficos de impresora no se reproducen.
- **Covox Speech Thing** y **Disney Sound Source:** DAC de 8 bits en el puerto paralelo, como los que admiten muchos
  juegos de 1989-1993.

## Partidas en red (IPX)

**Puertos → Red IPX.** Uno de los equipos abre la partida y los demás se unen escribiendo su nombre o su IP. En el juego se
elige la red IPX; no hay que cargar nada en DOS, porque el controlador está en la ROM (INT 2Fh AX=7A00h e INT 7Ah).

- Los paquetes viajan por UDP (puerto 213 si no se cambia) con el protocolo de IPXNET de DOSBox, así que un DOSBox puede
  unirse (`IPXNET CONNECT ip`) o abrir la partida (`IPXNET STARTSERVER`).
- Quien la abre tiene que permitirlo en el firewall de Windows. Para jugar por Internet hay que redirigir ese puerto UDP en
  el router o usar una VPN; el tráfico no va cifrado.
- Solo IPX: no hay SPX, NetBIOS ni TCP/IP para DOS (no se emula una tarjeta NE2000).

## Atajos del emulador

| Teclas | Acción |
|---|---|
| F11 o Alt+Intro | Pantalla completa |
| Ctrl+Mayús+C / V | Copiar la pantalla / pegar tecleando |
| Ctrl+Alt+F1 / F2 / F3 | CPU al 100 % / −10 % / +10 % |
| Ctrl+Alt+F5 / F9 | Guardado rápido / carga rápida |
| Ctrl+Alt+F6 | Captura PNG |
| Ctrl+Alt+F7 / F8 | Grabar sonido / vídeo (otra vez para parar) |
| Ctrl+Alt+F10 (mantener) | Avance rápido |

Ninguno llega a DOS. **Ayuda → Teclado y atajos** los muestra sobre un teclado dibujado.

## 4DOS (completado con Tab)

Con **Configuración → Usar 4DOS** (activado por defecto) el emulador copia 4DOS 8.00 en `C:\4DOS` y añade
`SHELL=C:\4DOS\4DOS.COM C:\4DOS /E:1024 /P` a CONFIG.SYS, todo en el overlay. Una línea SHELL= que ya hubiera se
comenta con `REM [4DOS]` y se restaura al desactivarlo. Tab completa nombres de fichero
y directorio, F7 muestra la lista, ↑/↓ recorren el historial y F1 abre la ayuda.

4DOS es software libre de JP Software (licencia en `src/Emu.App/4dos/LICENSE.TXT`), distribuido sin modificar;
procede del archivo de FreeDOS en ibiblio (`4dos800.zip`).

## Cómo funciona el BIOS

El BIOS está escrito en C#. La ROM en `F000h` contiene stubs mínimos en las direcciones canónicas del PC/AT;
cada stub ejecuta la trampa `FE 38 nn nn` (un opcode indefinido) y el método C# correspondiente hace el trabajo.
INT 16h espera tecla con `HLT`, así que la CPU duerme cuando DOS está ocioso.

- **Fuentes:** se extraen de `C:\DOS\EGA.CPI` de la propia imagen (página 437; caché en `%APPDATA%\MsDosMemories\fonts`).
  Si no se encuentran, se usa `vgaoem.fon` de Windows. DISPLAY.SYS/MODE CON CODEPAGE cargan la 850 vía INT 10h AX=11xxh.
- **Teclado:** se envían los scancodes físicos; la distribución la aplica `KEYB SP` dentro de DOS, como en un PC real.
- **Discos:** en modo `Overlay` los cambios van a `%APPDATA%\MsDosMemories\overlays` y la imagen original no se modifica.
- **Vídeo bajo un monitor V86:** si INT 10h llega desde V86 (EMM386, Windows 386), al acabar la ROM vuelve a
  escribir con `OUT` los registros de la VGA que han cambiado (todos tras un cambio de modo). En el hardware no
  cambia nada, pero el controlador de vídeo de Windows 3.x (*vddvga), que lleva la cuenta del estado de cada máquina
  virtual atrapando los puertos, se entera del modo nuevo. Sin esto Windows se paraba con «Error en la
  inicialización del video».

## Instalar MS-DOS en un disco nuevo

**Archivo → Instalar MS-DOS en un disco nuevo...** crea un disco vacío (20-500 MB, 16 cabezas × 63 sectores) en
`%APPDATA%\MsDosMemories\discos` y un perfil que arranca desde el disco 1. El programa de instalación hace FDISK,
FORMAT y la copia; cuando pida otro disquete, cámbialo en **Unidades → A:**. Cuando C: ya arranca, el perfil deja de
insertar el disco 1 por sí solo. Con 6.22 la instalación completa tarda ~30 s.

### Otras versiones e idiomas (WinWorld)

**Archivo → Descargar MS-DOS (descarga externa)** (o el botón **Descargar MS-DOS (descarga externa)** de la bienvenida, que aparece mientras no
hay ninguna versión) despliega las versiones de 3.31 a 6.22 y abre en el navegador la página de la elegida en
<https://winworldpc.com/product/ms-dos>, con sus idiomas. Descarga la variante de disquetes de 3,5" (1,44 MB),
que llega como `.7z`. El emulador no la descarga por sí mismo: WinWorld pasa por una página de servidores, limita
las descargas diarias y MS-DOS sigue teniendo derechos de autor.

**Archivo → Importar disquetes de MS-DOS...** acepta ese `.7z` (o un `.zip`, `.rar`, una carpeta o las imágenes
sueltas). Se queda con los ficheros que miden lo que un disquete (160 KB-2,88 MB, también dentro de archivos
anidados), los copia a `%APPDATA%\MsDosMemories\disquetes\<versión>` en orden (Disk1, Disk2… Disk10) y crea un
perfil con la versión y el idioma sacados del nombre (`Microsoft MS-DOS 6.22 [Spanish] (3.5).7z` →
«MS-DOS 6.22 (español)»). Después ofrece crear el disco duro y arrancar la instalación como arriba.

## Windows 3.x

**Archivo → Descargar Windows 3.11 (descarga externa)** abre <https://winworldpc.com/product/windows-3/311> en el navegador
(la descarga la haces tú). **Archivo → Instalar Windows 3.x desde disquetes (.7z)...** lee lo descargado
(imágenes de disquete o los ficheros ya sacados de los discos, que es como viene Windows 3.11 en español), copia
todo a `C:\WININST` del perfil activo (sobre los cambios del disco: la imagen original no se toca; así el instalador
no pide cambiar de disquete), añade `HIMEM.SYS` a CONFIG.SYS si falta y reinicia la máquina. Después se ejecuta en
el prompt la orden que indica: `C:\WININST\INSTALAR` en la versión española, `C:\WININST\SETUP` en otras. Con el
.7z español de WinWorld el instalador pasa la parte de DOS y entra en la gráfica. Windows for Workgroups 3.11 llega
al Administrador de programas en modo 386 mejorado (CPU 386 o 486). Windows no se incluye con el emulador.

Las instalaciones hechas en `C:\WINDOWS` guardan esa ruta en SYSTEM.INI y PROGMAN.INI, por eso no arrancan desde
una unidad del anfitrión sin cambiarlas. Para probar con una ya hecha: `Emu.Boot … --install-windows CARPETA`.

## Unidades del anfitrión

Menú **Unidades → Montar una carpeta o un zip...** (o la lista `mounts` de `config.json`). Un `.zip`, `.7z` o `.rar`
se extrae una vez a una caché y se monta esa carpeta: lo que escriba el programa se conserva entre sesiones y el
archivo original no cambia. Al arrancar DOS, el emulador localiza
sus estructuras internas en memoria (List of Lists por la cabecera del dispositivo NUL, CDS y SDA), marca las letras como
unidades de red y engancha INT 2Fh cuando COMMAND.COM ya está en marcha (con `DOS=HIGH` el núcleo reescribe los
vectores al pasar a la HMA). No hace falta ningún TSR ni driver dentro de DOS.

- `LASTDRIVE=Z` se añade solo a CONFIG.SYS en el overlay (la imagen original no cambia).
- Los nombres largos se ven en 8.3 (`Mi documento.txt` → `MIDOCU~1.TXT`), siempre igual para el mismo directorio.
- COPY conserva la fecha original; las unidades de solo lectura rechazan cualquier escritura.
- Las unidades están disponibles a partir del primer prompt (no dentro de AUTOEXEC.BAT).

## Estructura

| Proyecto | Contenido |
|---|---|
| `src/Emu.Core` | CPU x86 (`X86/`), buses de memoria y E/S (`Bus/`), planificador de eventos (`Timing/`), idiomas de la interfaz (`Lang.cs`, `EnglishTexts.cs`) |
| `src/Emu.Hardware` | PIC 8259 ×2, PIT 8254, DMA 8237, teclado 8042, CMOS/RTC, VGA y S3 Trio64, CGA/Tandy/Hercules, tarjetas de sonido y sintetizador SoundFont (`Audio/`), puerto de juegos, UART 16550 (`Serial/`), puerto paralelo |
| `src/Emu.Storage` | Imágenes de disco, overlay de escritura, geometría CHS, lector FAT12/16, importación de disquetes y archivos comprimidos |
| `src/Emu.Machine` | BIOS emulado (`Bios/`), redirector de red de DOS (`Dos/`), máquina completa, bucle en tiempo real, renderizado de texto, módem y null-modem por TCP (`Serial/`), red IPX por UDP (`Network/`), impresora a PDF (`Printing/`) |
| `src/Emu.HostFs` | Carpetas del anfitrión vistas desde DOS (nombres 8.3, atributos, fechas) e imágenes de CD (ISO 9660 y CUE/BIN) |
| `src/Emu.Config` | `config.json`: perfiles por versión, máquina, unidades montadas |
| `src/Emu.App` | Interfaz WPF (`MsDosMemories.exe`) |
| `tools/Emu.CpuTest` | Ejecuta la suite SingleStepTests contra la CPU |
| `tools/Emu.Boot` | Arranca una imagen sin interfaz y vuelca la pantalla (diagnóstico) |
| `tools/dos` | Fuente de las utilidades de DOS que trae el emulador (`CDPLAY.COM`) |
| `tests/Emu.Tests` | Tests xUnit |

## Uso

```powershell
dotnet build
dotnet test
dotnet run -c Release --project src/Emu.App
```

La configuración vive en `%APPDATA%\MsDosMemories\config.json`. La variable de entorno `EMU_DATA_DIR` la cambia de carpeta, con
todos los datos (para probar sin tocar los tuyos). La primera vez se crea a partir de `src/Emu.App/config.default.json`.

El idioma se elige en **Archivo → Configuración → Idioma** (`language` en `config.json`: `Spanish` o `English`) y cambia al
momento, sin reiniciar la máquina. En el código los textos se escriben en español: `T("...")` o `T($"... {valor}")` en C#
(`N("...")` en las tablas estáticas) y `{l:Tr '...'}` en XAML. Su traducción va en `src/Emu.Core/EnglishTexts.cs`; los
tests fallan si falta alguna.

**Compila siempre en Release para jugar.** En Debug la CPU emulada va unas 5 veces más despacio y el sonido se corta; con
el depurador conectado, unas 4 veces, porque desactiva las optimizaciones aunque la compilación sea Release. En VS Code y
sus derivados, **Ejecutar sin depurar** (Ctrl+F5) no sirve con netcoredbg, que se engancha igualmente: usa la configuración
«MS-DOS Memories (rápido, sin depurador)», que compila en Release y relanza la aplicación sola fuera del depurador, o la
tarea «Ejecutar MS-DOS Memories (rápido, sin depurador)». La barra de estado
avisa cuando el emulador es una compilación Debug o tiene el depurador conectado.

### Paquete para Microsoft Store

```powershell
dotnet build installer/DosMemories.Msix -c Release
```

Deja en `artifacts/installer` el paquete `DosMemories-<versión>-x64.msix`, con .NET incluido. En la Store se llama **DOS
Memories** y lleva otro icono, porque «MS-DOS» y su logotipo son marcas de Microsoft: es la configuración de compilación
`Store`. También cambia que el primer arranque usa el idioma de Windows. La versión está en `Directory.Build.props`, y la
identidad de la aplicación en Partner Center, en `installer/DosMemories.Msix/Store.props`. El paquete va sin firmar (lo
firma la Store) y nunca incluye los disquetes de `disquetes/`.

### Publicar una versión

Al subir una etiqueta `vN.N.N`, GitHub Actions ([release.yml](.github/workflows/release.yml)) compila, pasa los
tests y crea una release con `MsDosMemories-N.N.N-win-x64.zip`: un solo ejecutable autocontenido (no hace falta
instalar .NET) junto a la carpeta de 4DOS y la configuración por defecto.

```powershell
git tag v1.0.0
git push origin v1.0.0
```

### Herramientas

```powershell
# Suites de la CPU (datos en testdata/, fuera de git: ~730 MB y ~600 MB)
powershell -File tools/download-8088-tests.ps1
powershell -File tools/download-80386-tests.ps1
dotnet run -c Release --project tools/Emu.CpuTest                 # 8088: --only 00,F6.7  --limit 500  --all  --show 5
dotnet run -c Release --project tools/Emu.CpuTest -- --suite 386   # 386:  --only 6601,0FA4

# Arranque sin interfaz: imagen, segundos emulados, CPU, texto a teclear (scancodes de EE. UU.)
# --config sustituye CONFIG.SYS solo en memoria (la imagen no se modifica)
dotnet run -c Release --project tools/Emu.Boot -- F:\ruta\hd622.img 15 --cpu 386 --type "mem`n"
dotnet run -c Release --project tools/Emu.Boot -- F:\ruta\hd622.img 20 --cpu 386 --config "DEVICE=C:\DOS\HIMEM.SYS\nDEVICE=C:\DOS\EMM386.EXE RAM\nDOS=HIGH,UMB\n"
```

Trazas por la salida de error (variables de entorno a `1`): `EMU_TRACE_REDIRECTOR`, `EMU_TRACE_KBC` (8042),
`EMU_TRACE_MOUSE` (llamadas a INT 33h), `EMU_TRACE_SPEAKER` (puertos del PIT/61h e INT 15h) y `EMU_TRACE_GP`
(los primeros #GP y uno de cada 50.000, con su dirección y sus bytes).

En los guiones de Emu.Boot (`--script`), `bench N` mide MIPS y `where N` toma N muestras de dónde está la CPU
(CS:EIP y modo): sirven para ver si el tiempo se va en el programa o en el monitor de EMM386.

Para depurar en modo protegido: con `EMU_TRACE_RING=N` la CPU guarda las últimas N instrucciones (dirección y
registros); el guion las vuelca con `ring`, y `watch DIR [S]` las vuelca cuando cambia la palabra en esa dirección
física (con `EMU_WATCH_FROM=s` avanza instrucción a instrucción desde ese segundo). `lin DIR N` muestra N bytes
(hex) de memoria lineal a través de la paginación activa, p. ej. el código de un VxD de Windows. `--copy-dir
CARPETA=\DESTINO` copia una carpeta del anfitrión a la imagen (en memoria) antes de arrancar.

### Rendimiento con EMM386

Bajo EMM386 el programa corre en V86 y cada INT n provoca un #GP que EMM386 refleja desde modo protegido (deja
vacías las puertas de la IDT de esos vectores). Ese #GP se entrega sin excepción de .NET: lanzarla costaba más que
todo lo demás junto. En la línea de órdenes en espera (INT 16h/28h sin parar) son 26 MIPS frente a 34 sin
EMM386; el cálculo puro no pierde nada (46 frente a 47).

### Desviaciones conocidas de la CPU (386)

Comportamientos indefinidos del 386 real que se reproducen según lo observado en la suite: SHLD/SHRD de 16 bits con
contador > 16, SHL/SHR con contador mayor que el ancho, AAM 0, PUSHA/POPA con SP pequeño, POPAD con pila de 16 bits.
No se reproducen (19 casos): lecturas de puertos internos del 386EX (`IN 1Fh/21h`), un IDIV que en el chip devuelve
80h en vez de fallar, y una cadena REP que sobrescribe la instrucción siguiente ya cargada en la cola de prefetch.
Tampoco hay conmutación de tareas por hardware (TSS/puertas de tarea): ningún programa de DOS habitual la usa.

Los tests de arranque usan las imágenes de `F:\programas\emuladores\dosbox\dos` (o `EMU_DOS_IMAGES`); si no están, se omiten.

## Licencia

El código de MS-DOS Memories se distribuye con licencia [MIT](LICENSE). 4DOS conserva su propia licencia
(`src/Emu.App/4dos/LICENSE.TXT`), y MS-DOS, Windows y los demás programas que se ejecutan en el emulador son de sus
respectivos dueños.
