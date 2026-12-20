## Qué cambia

1. **Preparar el contrato en el Tenant TCE.** Desde «Usuarios» se asigna la responsabilidad Inbound a una Gestora CAE de un Operador CAE externo. La Gestora CAE puede localizar el contrato por las Empresas contratistas visibles. El buscador y los atajos ofrecen las acciones disponibles para su cuenta.
2. **Dar de alta el Tenant TEC.** Desde Plataforma se crea el Tenant propietario con su Empresa propia. Un Actor de Plataforma TALVEG con una concesión de Aprovisionamiento abre una Sesión Privilegiada para acreditar el CIF. Al terminar se puede revocar la concesión.
3. **Vincular y confirmar.** El Tenant TCE vincula el contrato con el CIF confirmado. La ficha relee el contrato y muestra «Vinculado». En el Tenant TEC, el aviso de Inicio distingue los contratos activos de los que requieren aceptación y permite confirmar al Cliente empresarial.
4. **Preparar el acceso.** El Tenant TCE publica las normas del Centro de Trabajo. El Tenant TEC acusa recibo, asigna a la Trabajadora y puede recargar las asignaciones. El recorrido incluye el rechazo del seguro y su renovación. El Tenant TEC puede combinar varios archivos en un PDF por requerimiento y consultar quién abrió los documentos.
5. **Subsanar y validar.** La cola paginada muestra las fechas del original. La Gestora CAE indica qué falta al marcar un documento incompleto. «Deshacer» espera a que termine la lectura de la cola. Tras un conflicto solo se recupera el borrador si la recarga sigue vigente. El Tenant TEC ve el motivo y aporta la corrección. Al validar el certificado de aptitud se transcribe su conclusión.
6. **Registrar la visita y cerrar el contrato.** La prueba registra la entrada y la salida, comprueba la visita en «Mis ingresos» y verifica que, al finalizar el contrato, el carné deja de dar acceso y la visita deja de mostrarse.

La señal de actividad conserva la cookie de sesión. La aplicación combina los PDF en un proceso aparte. La CI también ajusta la instalación de dependencias.

## PR que reúne y que se cierran al fusionarla

Las 20 cabezas son antecesoras de `01c13b4bc`. Al fusionar la #699 se cierran estas PR.

| Parte del recorrido | PR y cabeza comprobada |
| --- | --- |
| Responsabilidad Inbound, alta y acreditación | #679 (`a15763adf`), #680 (`bf4553098`), #686 (`1a3f2f491`), #687 (`58ba15049`) |
| Aviso, vínculo y navegación | #683 (`84b109ac2`), #689 (`41149edf9`), #696 (`accf71635`), #697 (`f740b6428`) |
| Documentos, historial y seguro | #673 (`dde26a5c2`), #682 (`a97b7c56c`), #691 (`dd8d9068f`) |
| Cola y validación | #681 (`7d320ebb4`), #690 (`be78bb0bb`), #694 (`e0288cb7d`) |
| Recorridos de navegador | #674 (`493b97024`), #685 (`a3f708fa5`), #692 (`133911ef3`), #695 (`753465236`) |
| CI y actividad de sesión | #688 (`b06e787b2`), #693 (`1b8cfc212`) |

## Por qué

Las pruebas de cada rama por separado dejaban sin comprobar cómo encajaban los pasos de la demo. Al integrarlas hubo que ajustar el CIF del Tenant TCE, la subida del seguro y el selector de archivos. La #699 permite probar todo el recorrido sobre una misma versión.

## Evidencia

- **FACT · Local** — En `966ee6a3c` la compilación terminó sin avisos y pasaron las pruebas de Web (17.658), Application (12.759) y Architecture.
- **FACT · CI** — En [la ejecución de `ab00d3953`](https://github.com/christophercastrop/Project-Hydra/actions/runs/49211934107) pasaron la compilación, las pruebas unitarias y los cuatro bloques de navegador. El [primer bloque](https://github.com/christophercastrop/Project-Hydra/actions/runs/49211934107/job/151396529587) pasó 104 de 104 pruebas, incluidos los dos recorridos ampliados. El primero comprueba que una concesión revocada ya no permite abrir la Sesión Privilegiada. El segundo comprueba que la visita deja de aparecer en «Mis ingresos» tras el cierre.
- **FACT · Diff** — `origin/main...01c13b4bc` comprende 297 ficheros. No hay migraciones ni cambios en la instantánea del modelo.
- **Cabeza final** — [PRUEBAS]

## Huecos declarados

- No consta una ejecución local de integración ni de navegador del conjunto. Al consultar la CI de `ab00d3953` había pasado el primer bloque de integración y los otros tres seguían en curso. Esa ejecución no cubre los cambios posteriores.
- El recorrido de alta usa el enlace de activación que muestra la pantalla. No comprueba la entrega por correo.
- En `01c13b4bc` quedó abierta una observación de gravedad media sobre la correspondencia entre la búsqueda y los datos visibles en la ficha. Las observaciones de gravedad baja afectan a los textos en español y catalán, las cabeceras a 375 px y la apertura de Aprovisionamiento. Falta acreditar la revisión completa del alta del Tenant propietario, del registro de servicios del Tenant TEC y del envío del motivo de apertura.

## Revisión Codex

Revisor: revisor-puente
SHA revisado: [CABEZA]
Cobertura: En `5755e96ea` se revisaron 30 de 30 ficheros de integración y se consultaron 16 de 289 como contexto. En `01c13b4bc` se revisaron 15 de 15 ficheros de búsqueda, vínculo e interfaz y 14 de 14 de sesión y Plataforma. Ninguna de estas pasadas cubre por sí sola el conjunto.
Refutación: Se contrastaron los cambios de contrato durante una recarga, los veredictos simultáneos, «Deshacer», el CIF confirmado en ambas vías de vínculo, la visibilidad por Tenant y Asignación de Cartera, la actividad de sesión y la vigencia de las concesiones de Aprovisionamiento.
Veredicto: [VEREDICTO]
