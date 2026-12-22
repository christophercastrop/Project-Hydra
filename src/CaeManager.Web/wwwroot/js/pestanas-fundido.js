// Fundido entre pestañas (DDL-084, 07 § 6) para Pestanas.razor: lo que sale se va en --motion-fast mientras lo
// que entra aparece en --motion-base.
//
// El contenido lo pinta la pantalla consumidora según la pestaña activa, así que el componente no puede pintar
// el anterior una segunda vez (duplicaría cargas, formularios e id). Lo que se desvanece es una copia inerte del
// DOM, tomada al pulsar la pestaña (antes de que el circuito conteste) y puesta en el hueco .pestanas-eco del
// componente. No hay llamada al servidor ni se espera a nada: el contenido nuevo es el de siempre y se usa desde
// el primer instante. Sin este script, o sin circuito, no pasa nada: el panel se ve entero.
//
// La señal de que la pestaña ha cambiado es el aria-labelledby del panel, que no cambia al repintar ni existe en
// la primera carga. Un cambio sin pulsación en la pestaña (desde la URL o desde código) solo tiene entrada.
(function () {
    const PANEL = 'pestanas-panel';
    const PANEL_COPIADO = 'pestanas-panel-eco';
    const BOTON = '.pestanas-lista > [role="tab"]';

    // Una pulsación con teclado llega como keydown y como click: la segunda reutiliza la copia de la primera.
    const MISMA_PULSACION_MS = 500;
    // Pasado este tiempo la copia ya puede no ser lo que se ve: el cambio solo tiene entrada.
    const CADUCIDAD_MS = 5000;
    // Copiar un panel mayor retrasaría la pulsación: el cambio solo tiene entrada.
    const ELEMENTOS_MAXIMOS = 2000;

    // Lo que haría que la copia se confunda con el original: identificadores, nombres de campo (un radio copiado
    // con el mismo name desmarca al original), nombres accesibles y los ganchos de otros guiones y de las pruebas.
    const ATRIBUTOS_QUE_SOBRAN = new Set([
        'id', 'name', 'for', 'form', 'tabindex', 'accesskey', 'autofocus', 'title',
        'aria-label', 'aria-labelledby', 'aria-describedby', 'aria-controls', 'aria-live',
        'data-testid', 'data-keytip', 'data-version', 'data-fila-enfocada', 'data-atajos-ficha'
    ]);
    const PAPELES_QUE_SOBRAN = new Set(['tablist', 'tab', 'tabpanel', 'dialog', 'alertdialog', 'alert', 'status']);

    const reducir = window.matchMedia('(prefers-reduced-motion: reduce)');
    // Panel real -> la copia tomada al pulsar, a la espera de que la pestaña cambie de verdad.
    const fotos = new WeakMap();

    // Una copia con la altura, el desplazamiento interior y lo pintado que tiene el panel ahora mismo.
    function fotografiar(panel) {
        const copia = panel.cloneNode(true);
        const originales = [panel, ...panel.querySelectorAll('*')];
        const copiados = [copia, ...copia.querySelectorAll('*')];
        const desplazados = [];

        originales.forEach(function (original, i) {
            const nodo = copiados[i];
            if (original instanceof HTMLSelectElement) nodo.selectedIndex = original.selectedIndex;
            if (original instanceof HTMLCanvasElement && original.width && original.height) {
                nodo.getContext('2d')?.drawImage(original, 0, 0);
            }
            if (original.scrollTop || original.scrollLeft) {
                desplazados.push([nodo, original.scrollTop, original.scrollLeft]);
            }
            // Insertar la copia de un marco o de un vídeo volvería a pedirlo al servidor: queda su hueco.
            if (original.matches('iframe, object, embed, video, audio')) {
                const hueco = document.createElement('div');
                hueco.style.width = original.offsetWidth + 'px';
                hueco.style.height = original.offsetHeight + 'px';
                nodo.replaceWith(hueco);
            }
        });

        copiados.forEach(function (nodo) {
            for (const { name } of [...nodo.attributes]) {
                // _bl_…: con él, una ElementReference de Blazor podría resolver a la copia.
                if (ATRIBUTOS_QUE_SOBRAN.has(name) || name.startsWith('_bl_')) nodo.removeAttribute(name);
            }
            if (PAPELES_QUE_SOBRAN.has(nodo.getAttribute('role'))) nodo.removeAttribute('role');
            if (nodo.classList.contains(PANEL)) nodo.classList.replace(PANEL, PANEL_COPIADO);
        });

        return {
            origen: panel.getAttribute('aria-labelledby'), hora: performance.now(),
            copia, alto: panel.offsetHeight, desplazados
        };
    }

    function alPulsar(evento) {
        const boton = evento.target.closest?.(BOTON);
        if (!boton || reducir.matches || boton.getAttribute('aria-selected') === 'true') return;

        const panel = boton.closest('.pestanas')?.querySelector(':scope > .' + PANEL);
        // Sin contenido dentro del panel (la pantalla lo pinta fuera) no hay nada que desvanecer.
        if (!panel?.firstElementChild) return;

        const previa = fotos.get(panel);
        if (previa && previa.origen === panel.getAttribute('aria-labelledby')
            && performance.now() - previa.hora < MISMA_PULSACION_MS) return;

        fotos.delete(panel);
        if (panel.getElementsByTagName('*').length <= ELEMENTOS_MAXIMOS) fotos.set(panel, fotografiar(panel));
    }

    // Alto de la copia: el que tenía, sin pasar del mayor entre el panel nuevo y lo que queda visible. Así no
    // alarga el desplazamiento (no asoman barras) ni se corta de golpe cuando lo que entra es mucho más bajo.
    function altoDeLaCopia(hueco, altoNuevo, altoAnterior) {
        let limite = document.documentElement.clientHeight;
        for (let nodo = hueco.parentElement; nodo && nodo !== document.body; nodo = nodo.parentElement) {
            if (/auto|scroll/.test(getComputedStyle(nodo).overflowY)) {
                limite = Math.min(limite, nodo.getBoundingClientRect().top + nodo.clientTop + nodo.clientHeight);
                break;
            }
        }
        return Math.min(altoAnterior, Math.max(altoNuevo, limite - hueco.getBoundingClientRect().top));
    }

    function fundir(panel, anterior) {
        const foto = fotos.get(panel);
        fotos.delete(panel);

        // Lo que quedara del cambio anterior se quita antes de empezar: nunca hay dos copias.
        const hueco = panel.parentElement.querySelector(':scope > .pestanas-eco');
        hueco?.replaceChildren();
        panel.getAnimations().forEach(animacion => animacion.cancel());
        if (reducir.matches) return;

        const estilo = getComputedStyle(panel);
        const duracion = token => parseFloat(estilo.getPropertyValue(token)) || 0;
        const easing = estilo.getPropertyValue('--ease-standard').trim() || 'ease';

        // Sin fill: al terminar o cancelarse, el panel se queda con su opacidad de siempre.
        panel.animate([{ opacity: 0 }, { opacity: 1 }], { duration: duracion('--motion-base'), easing });

        if (!hueco || !foto || foto.origen !== anterior || performance.now() - foto.hora > CADUCIDAD_MS) return;

        const { copia } = foto;
        hueco.append(copia);
        copia.style.height = altoDeLaCopia(hueco, panel.offsetHeight, foto.alto) + 'px';
        for (const [nodo, arriba, izquierda] of foto.desplazados) {
            nodo.scrollTop = arriba;
            nodo.scrollLeft = izquierda;
        }

        const retirar = () => copia.remove();
        const salida = copia.animate([{ opacity: 1 }, { opacity: 0 }],
            { duration: duracion('--motion-fast'), easing, fill: 'forwards' });
        salida.onfinish = retirar;
        salida.oncancel = retirar;
        // Red de seguridad: con la pestaña del navegador en segundo plano la animación no avanza.
        setTimeout(retirar, duracion('--motion-base'));
    }

    // Fase de captura: la copia se toma antes de que Blazor reciba la pulsación. Intro y Espacio se escuchan
    // también en keydown porque el componente activa la pestaña ahí.
    document.addEventListener('click', alPulsar, true);
    document.addEventListener('keydown', function (evento) {
        if (evento.key === 'Enter' || evento.key === ' ') alPulsar(evento);
    }, true);

    // Si el cambio no llegó a producirse (aviso de cambios sin guardar) y después se escribe en el panel, la
    // copia pendiente ya no es lo que se ve.
    document.addEventListener('input', function (evento) {
        const panel = evento.target.closest?.('.' + PANEL);
        if (panel) fotos.delete(panel);
    }, true);

    new MutationObserver(function (cambios) {
        const vistos = new Set();
        for (const { target: panel, oldValue: anterior } of cambios) {
            if (vistos.has(panel) || !panel.classList.contains(PANEL)) continue;
            vistos.add(panel);

            const actual = panel.getAttribute('aria-labelledby');
            // El prefijo es el de la instancia: si cambia, no es un cambio de pestaña sino otro componente
            // reutilizando el nodo (navegación mejorada).
            if (!anterior || !actual || anterior === actual) continue;
            if (anterior.split('-tab-')[0] !== actual.split('-tab-')[0]) continue;

            fundir(panel, anterior);
        }
    }).observe(document.documentElement, {
        subtree: true,
        attributes: true,
        attributeFilter: ['aria-labelledby'],
        attributeOldValue: true
    });
})();
