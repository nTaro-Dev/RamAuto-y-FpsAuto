# Regalo Tom Navidad

Dos apps pequeñas y gratuitas para Windows 10 y 11 (64 bits). Descárgalas en **Releases**, no hay que instalar nada.

## RamAuto

Limpia la RAM de las apps que no estás usando.

![RamAuto](imagenes/ramauto.png)

- Limpia solo al llegar al límite que elijas, o al momento con **Ctrl+Alt+L**.
- Muestra qué apps gastan más RAM. Puedes cerrarlas, forzar su cierre o protegerlas.
- No toca la app que estás usando, FpsAuto, Roblox ni los anticheats más conocidos.
- **Modo administrador** opcional: también limpia servicios y cachés de Windows.

No sustituye a tener más RAM.

## FpsAuto

Agranda un juego en ventana a pantalla completa y crea fotogramas intermedios (x2, x3 o x4).

![FpsAuto](imagenes/fpsauto.png)

1. Pon el juego en modo ventana.
2. Entra al juego y pulsa **Ctrl+Alt+S**. Púlsalo otra vez para parar.

Si la gráfica no puede con los fotogramas elegidos, FpsAuto baja solo y te avisa.

Los fotogramas generados dan fluidez, pero añaden un poco de retraso. Para ganar FPS reales, baja la resolución del juego desde la app.

**Contador de FPS universal:** actívalo en la ventana o con **Ctrl+Alt+F**. Muestra los FPS de la ventana que estés usando, sea un juego o una app, también Minecraft Java. Cuenta lo que llega a la pantalla: si el juego va más rápido que el monitor, verás por ejemplo `165+`.

Solo captura la imagen del juego, no lo modifica. Aun así, no se puede garantizar cómo reaccionará cada anticheat.

## Avisos de Windows

Las apps no tienen firma digital, así que puede salir "Windows protegió su PC". Windows Defender marcó una versión anterior de RamAuto como `Bearfoos.A!ml`. Si tu antivirus bloquea alguna, no lo desactives: abre un *issue*.

## Si algo falla

Las apps guardan el detalle en `error.txt`, en su carpeta. Adjúntalo al abrir un *issue*.

## Compilar

Con el SDK de .NET 10 instalado, ejecuta `compilar.ps1`. Las apps quedan en `dist`.
