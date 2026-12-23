// Intro mantenido sobre un botón repite el clic mientras no se suelte la tecla. En un botón cuya acción depende de lo que la
// persona está viendo (Boton.FijarAlPintar), la repetición caería sobre el pintado siguiente sin que nadie lo haya leído: un envío
// rechazado porque la conversación cambió saldría solo tras releerla. El servidor no puede distinguirlo, porque el clic que genera
// el teclado llega igual que uno nuevo, así que se corta aquí. La primera pulsación y las siguientes tras soltar sí cuentan.
// Espacio no hace falta: activa el botón al soltar la tecla.
(function () {
    'use strict';

    document.addEventListener('keydown', function (evento) {
        if (!evento.repeat || evento.key !== 'Enter') return;
        if (!(evento.target instanceof Element) || !evento.target.closest('button[data-una-pulsacion]')) return;
        evento.preventDefault();
    }, true);
})();
