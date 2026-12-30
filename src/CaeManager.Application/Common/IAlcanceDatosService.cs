namespace CaeManager.Application.Common;

/// <summary>
/// Resuelve qué Clientes/Centros/Empresas/Subcontratas/Trabajadores/
/// Vehículos puede ver el usuario actual, según su rol (ver Roles.cs en
/// CaeManager.Infrastructure.Identity — Application no puede referenciarlo
/// directamente, así que la implementación real vive en Infrastructure).
///
/// Cada método devuelve null cuando el rol no tiene restricción
/// (Administrador, DireccionCae, Consulta ven todo) — los handlers de
/// Query interpretan null como "no añadir ningún filtro". Un rol
/// restringido (GestorCae, CoordinadorCae, Cliente) sin ningún Cliente
/// visible todavía devuelve una lista VACÍA, nunca null, para que un
/// filtro `Contains` sobre una lista vacía no deje pasar nada por accidente.
///
/// Asignación de Cartera universal (decisión del propietario 2026-09-23): un
/// GestorCae con una cartera de ámbito universal vigente sobre el Tenant actual
/// —o un CoordinadorCae con un Gestor a su cargo que la tenga— recibe en TODOS
/// los métodos de rama el Tenant entero, no solo lo que se deriva de sus
/// Clientes empresariales: Centros, Subcontratas, Trabajadores y Vehículos sin
/// Centro, Relación Empresarial ni Asignación que los una a un Cliente. Como
/// listas EXPLÍCITAS, nunca null, y con <c>TieneAccesoTotalAsync</c> en false:
/// es autoridad de Operación, no de Propiedad, y lo que no es operativo
/// (usuarios, configuración, delegaciones) no se decide con estas listas. Las
/// variantes «ParaGestion» siguen el mismo alcance (se ve y se gestiona); el
/// rol Cliente no cambia.
///
/// Lente de demo (<see cref="CaeManager.Application.VistaDemo.IVistaDemoActual"/>): en un entorno
/// de demo con la función activada, una cuenta Administrador/DireccionCae de un Tenant de demo
/// puede pedir la vista «Gestor CAE» de un Gestor concreto. Entonces el alcance devuelto es el
/// real ∩ la cartera de ese Gestor (y <c>TieneAccesoTotalAsync</c> pasa a false). La lente solo
/// ESTRECHA —nunca amplía— y, como estos métodos también los consultan los comandos, un comando
/// ve el mismo alcance estrechado que un Gestor real: solo puede ser más estricto, jamás menos.
///
/// Se aplica a las consultas de LISTADO (tablas, Dashboard, Alertas,
/// Reportes) y a los selectores que cuelgan algo de una entidad ya existente
/// (Documento, Gestión, Proyecto...). La excepción son los selectores de
/// Trabajador que piden explícitamente la base general
/// (AlcanceSelectorTrabajadores.BaseGeneralDelTenant, ver allí sus
/// consumidores): el de Asignación masiva se deja sin restringir a propósito,
/// porque un mismo Trabajador de una Subcontrata puede prestar servicio a
/// Clientes empresariales de distintos Gestores CAE, y hace falta poder crear
/// su primera Asignación aunque todavía no aparezca en la cartera visible.
/// </summary>
public interface IAlcanceDatosService
{
    /// <summary>True para Administrador/DireccionCae/Consulta — sin restricción de cartera.</summary>
    Task<bool> TieneAccesoTotalAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// ¿Alcanza quien mira, en el Tenant actual, el Tenant entero en las ramas operativas? Verdadero con
    /// acceso total o con una Asignación de Cartera de ámbito universal efectiva (la del Gestor CAE o la
    /// de un Gestor a cargo del Coordinador CAE), siempre después de la lente de demo, que solo estrecha.
    /// Falso con una lista explícita de Clientes empresariales, con el rol Cliente o sin nada.
    ///
    /// <para>
    /// No es una lista de filas visibles: es la condición para enseñar un agregado de Tenant (un recuento del
    /// Tenant entero, sin filas) que no se puede recortar por las listas de este servicio, como las bajas del
    /// Cuadro de dirección, que cuentan filas eliminadas que ya no están en ninguna lista; y también la que
    /// piden los actos de escritura que valen para todo el Tenant y no se pueden acotar a una cartera
    /// (reabrir un mes del Cuadro de dirección, las plantillas de requisitos por Actividad o por riesgo, y
    /// Confirmar el aviso del hueco de un buzón, que la pide al Gestor CAE y al Coordinador CAE, no al
    /// Administrador). Quien no lo cumple no ve ese agregado ni hace ese acto.
    /// </para>
    /// <para>
    /// <c>RestaurarTrabajador</c> usa esta condición como atajo de la comprobación de cartera para una fila.
    /// Coincide con el alcance universal de la baja: <see cref="ObtenerTrabajadorIdsVisiblesAsync"/> abarca
    /// a todos los Trabajadores del Tenant propietario por ámbito efectivo <c>SinRestriccion</c> (devuelve
    /// <see langword="null"/>) o <c>TenantEntero</c> (devuelve todos los Ids). Con un ámbito efectivo acotado,
    /// la restauración comprueba el empleador persistido del Trabajador eliminado.
    /// </para>
    /// <para>
    /// Las Incidencias de Centros eliminados (<c>AlcanceDeIncidencias</c>) también se deciden por fila con ella: esta condición
    /// decide si se listan, se exportan, se cuentan y se gestionan, porque la lista de Centros solo trae los vivos.
    /// La implementación por defecto, para los dobles de prueba, se queda en el acceso total: falla cerrado.
    /// </para>
    /// </summary>
    Task<bool> AlcanzaElTenantEnteroAsync(CancellationToken cancellationToken = default) =>
        TieneAccesoTotalAsync(cancellationToken);

    /// <summary>
    /// ¿Ve quien mira, en el Tenant actual, la cola de triaje de Comunicaciones (una <c>Conversacion</c> sin
    /// <c>ClienteId</c> ni <c>EmpresaId</c>)? Es la única puerta de la rama de triaje de
    /// <see cref="VisibilidadConversacion"/>, que usan la lista, el detalle y todo consumidor de
    /// <see cref="AlcanceDatosServiceExtensions.ConversacionVisibleAsync"/>.
    ///
    /// <para>
    /// Verdadero con acceso total en el Tenant (que ya ata la Sesión Privilegiada a su Tenant objetivo). Fuera del
    /// acceso total, solo si el rol efectivo es un rol de gestión de Comunicaciones (Administrador, Dirección CAE,
    /// Coordinador CAE, Gestor CAE o Consulta) <b>y</b> el ámbito efectivo es el Tenant entero
    /// (<see cref="AlcanzaElTenantEnteroAsync"/>). Un rol nulo o desconocido, el rol Cliente, una Sesión Privilegiada
    /// sin acceso total o un ámbito efectivo acotado (cartera ∩ operación, ADR-011) no ven triaje: falla cerrado. Un
    /// hilo sin ancla no tiene cartera que lo acote, así que solo lo ve quien alcanza el Tenant entero.
    /// </para>
    ///
    /// <para>
    /// La implementación real y su lista de roles viven en Infrastructure; un test de paridad fija que esa lista,
    /// <c>RolesComunicaciones.Gestion</c> y <see cref="CaeManager.Application.Comunicaciones.AccesoATriage.Roles"/> no
    /// se separen. La implementación por defecto, para los dobles de prueba, se queda en el acceso total: falla cerrado.
    /// </para>
    /// </summary>
    Task<bool> TriajeVisibleAsync(CancellationToken cancellationToken = default) =>
        TieneAccesoTotalAsync(cancellationToken);

    /// <summary>
    /// Las conexiones del buzón personal propio de quien mira en el Tenant actual: la segunda condición de la rama sin
    /// ancla de <see cref="VisibilidadConversacion"/>. La decisión 2 del 2026-11-14 (DECISION_LOG, «Buzones de varios
    /// Tenants…») dice que el correo de un buzón personal que no se deja como registro «solo vive en la cuenta del Gestor
    /// CAE propietario». De ahí sale esta condición: el propietario ve esos hilos sin ancla aunque no alcance el Tenant
    /// entero, siempre que tenga en el Tenant actual un ámbito efectivo que conceda algo (ADR-011, cartera ∩ operación).
    /// Nadie más los ve por esta vía.
    ///
    /// <para>
    /// DESVIACIÓN PENDIENTE DE CHRIS: la decisión 2 no dice qué pasa con esos hilos cuando la conexión deja de estar
    /// Habilitada. R-3a falla cerrado: con la conexión Deshabilitada, en ConError o eliminada, la condición no se cumple y
    /// el propietario sin el Tenant entero deja de verlos en la lista y en el detalle. Si Chris decide otra cosa, cambia
    /// el filtro de estado de la implementación y los tests que lo fijan (VisibilidadTriageTests).
    /// </para>
    ///
    /// <para>
    /// Son las <c>ConexionIntegracion</c> del Tenant actual (filtro de Tenant, borrado lógico y RLS) que son personales
    /// (no <c>EsBuzonCompartido</c>), están habilitadas y cuyo <c>GestorPropietarioId</c> es el usuario de la sesión,
    /// <see cref="ICurrentUserService.ObtenerUsuarioActualIdAsync"/>: el mismo criterio de «el mío» que
    /// <c>ObtenerMensajesBuzonPersonalQuery</c> y que <see cref="ConexionIntegracionVisibleAsync"/>. Vacía (falla cerrado)
    /// con una Sesión Privilegiada de cualquier capacidad, Impersonación incluida (un Actor de Plataforma TALVEG no es
    /// Gestor CAE del Tenant, y el buzón del Usuario simulado no se abre por esta vía), con la lente de demo Gestor, sin rol
    /// efectivo de gestión de Comunicaciones, con un papel sin alcance de datos (una operación que ya no autoriza, o el papel
    /// Inbound fuera de una petición de Inbound), con un ámbito efectivo que no concede nada (sin Asignación de Cartera
    /// vigente, o ámbito ninguno), sin usuario o sin Tenant. Una conexión deshabilitada, con error o eliminada no entra
    /// (la desviación de arriba). La implementación por defecto, para los dobles de prueba, es vacía.
    /// </para>
    /// </summary>
    Task<IReadOnlyList<Guid>> BuzonesPersonalesPropiosAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<Guid>>([]);

    Task<IReadOnlyList<Guid>?> ObtenerClienteIdsVisiblesAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Recalcula la visibilidad sin reutilizar ni poblar la caché general. Si depende del equipo del
    /// Coordinador CAE, solo cuentan los miembros actuales cuya cartera se bloqueó en este intento.
    /// Sin soporte para esta comprobación no se concede visibilidad.
    /// </summary>
    Task<IReadOnlyList<Guid>?> ObtenerClientesEmpresarialesConEquipoBloqueadoAsync(
        EquipoBloqueado equipo, CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<Guid>?>([]);

    /// <summary>
    /// ¿Quien mira opera <b>desde el lado de gestión CAE</b>? Falso para el rol
    /// Cliente (usuario de portal). Es la misma frontera que trazan
    /// <see cref="ObtenerEmpresaIdsParaGestionAsync"/> y sus gemelos, para un
    /// artefacto interno que no cuelga de una lista sino de una fila que el
    /// usuario de portal SÍ lee: su propio Cliente empresarial está en su
    /// alcance de LECTURA —es lo que le deja abrir su ficha—, pero lo que el
    /// equipo de gestión anota SOBRE él (la «Nota interna», «Solo visible para
    /// tu equipo») no es contenido de portal.
    ///
    /// <b>No es una puerta de alcance y no falla cerrado por sí solo</b>: solo
    /// distingue al rol Cliente del resto, así que sin rol de negocio (Sesión
    /// Privilegiada) responde true. Se pregunta siempre DESPUÉS de comprobar
    /// que la fila es visible (<c>…VisibleAsync</c>), que es quien deniega; a
    /// diferencia de los <c>…ParaGestionAsync</c>, que llevan el alcance dentro.
    /// </summary>
    Task<bool> OperaDesdeElLadoDeGestionAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Documentos que quien mira NO puede leer aunque alcance a su titular: los generados desde una plantilla para un Cliente empresarial
    /// que no es el suyo o sin ninguna firma cuando es obligatoria. La firma de cobertura dudosa exige confirmación al abrir el archivo. Un Trabajador puede entrar en Centros de varios, y su ficha los reúne todos. Solo restringe al rol
    /// Cliente, el único que es un tercero respecto a ellos; para el resto, vacía. Es la misma regla que decide qué sale en los paquetes.
    /// <para>
    /// Se resta después de comprobar el titular; no concede nada. La aplican <c>DocumentosLegiblesAsync</c>, la puerta de todo lo que
    /// abre un Documento por su Id, y los listados que ofrecen abrirlo.
    /// </para>
    /// </summary>
    Task<IReadOnlyCollection<Guid>> ObtenerDocumentoIdsHechosParaOtroClienteAsync(CancellationToken cancellationToken = default);
    Task<IReadOnlyList<Guid>?> ObtenerCentroIdsVisiblesAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Los Centros sobre los que se <b>opera desde el lado de gestión CAE</b>:
    /// igual que <see cref="ObtenerCentroIdsVisiblesAsync"/> salvo para el rol
    /// Cliente (usuario de portal), que obtiene lista vacía. Mismo motivo que
    /// <see cref="ObtenerEmpresaIdsParaGestionAsync"/> (REC-153): la cartera de
    /// Centros se DERIVA de la de Clientes, así que a un contacto de una
    /// empresa cliente externa le salen sus propios Centros. Para LEER su
    /// estado eso es correcto; para un artefacto interno de gestión —el
    /// usuario y la contraseña con los que se entra al portal de la Plataforma
    /// CAE de un canal— no lo es. Tampoco para escribir en el Centro: es la
    /// segunda barrera de la edición y la baja (individual y en lote) del
    /// Centro, de sus canales de gestión documental (alta, edición, baja y
    /// marcar principal) y de su agenda de contactos (guardar y eliminar).
    ///
    /// <para>
    /// <b>Primera de las dos reglas de lectura del rol Consulta sobre el detalle
    /// de gestión</b> (opción C, decisión de Chris del 2026-11-14; DECISION_LOG,
    /// «Tanda 1 de decisiones pendientes», punto 1): la regla <b>operativa</b>.
    /// Este método solo excluye al rol Cliente (usuario de portal). Consulta es
    /// un rol de gestión en solo lectura, no de portal, sea cual sea la vía por
    /// la que la sesión lo tiene (su Tenant de origen, un Tenant beneficiario
    /// delegado por Asignación de Operación o la delegación heredada del acceso
    /// de soporte; decide el rol efectivo), así que recibe
    /// aquí su alcance normal y, con él, la información operativa: la dirección
    /// del portal (<c>UrlAcceso</c>) y las notas del canal. Para el rol Cliente
    /// sigue vigente la decisión del 2026-11-12 («B: estado, sin motivo»).
    /// La segunda regla, la de trazabilidad interna, se aplica en el servidor
    /// con <c>SituacionDocumentosEnCentrosService.RolesQueLeenReclamaciones</c>
    /// y corta cinco cosas, no solo una: el <b>registro</b> de un cambio de estado
    /// anotado a mano (su nota, su motivo y el Gestor CAE autor), la última
    /// reclamación de los documentos de la situación del Centro, las
    /// reclamaciones sin respuesta de Inicio
    /// (<c>ObtenerReclamacionesSinRespuestaQuery</c>, vacío), la última
    /// reclamación al Cliente del Centro (<c>ObtenerUltimaReclamacionClienteQuery</c>,
    /// null) y el último motivo de rechazo del historial de rechazos de la
    /// acreditación (<c>UltimoMotivoRechazo</c>, a null), porque
    /// <c>AcreditacionDocumentoPlataforma.CambiarEstadoAMano</c> guarda ahí
    /// también el de un rechazo anotado a mano sin distinguir su origen. Ese
    /// motivo se corta en las tres Queries que leen ese historial:
    /// <c>ObtenerAcreditacionesDelDocumentoQuery</c> (vista rápida de un
    /// Documento, 2026-11-14), <c>ObtenerDocumentosQuery</c> (listado de
    /// Documentos) y <c>ObtenerAcreditacionesPorProveedorQuery</c> (pestaña
    /// Plataforma de Documentos, Bandeja del Gestor y con ella «Requiere
    /// atención» de Inicio, pestaña Plataformas de Empresa 360 y
    /// <c>GET /extension/acreditaciones-pendientes</c>), las cuatro vías del
    /// 2026-11-15. El historial de reclamaciones enviadas no pasa por esa lista en el
    /// servidor (sus Queries acotan por cartera, no por rol) y se le corta a
    /// Consulta en la presentación (ver el comentario de esa lista).
    /// Añadir Consulta al corte de este método o a esa lista cambia la
    /// regla de producto, no es un ajuste de implementación.
    /// </para>
    /// </summary>
    Task<IReadOnlyList<Guid>?> ObtenerCentroIdsParaGestionAsync(CancellationToken cancellationToken = default);
    Task<IReadOnlyList<Guid>?> ObtenerEmpresaIdsVisiblesAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Las Empresas visibles <b>desde el lado de gestión CAE</b>: igual que
    /// <see cref="ObtenerEmpresaIdsVisiblesAsync"/> salvo para el rol Cliente
    /// (usuario de portal), que obtiene lista vacía.
    ///
    /// Existe porque la cartera de Empresas se DERIVA de la de Clientes (ver
    /// la implementación): a un contacto de una empresa cliente externa le
    /// salen ahí las contratistas relacionadas con su propio Cliente. Para
    /// LEER documentación eso es correcto —es justo lo que un portal CAE
    /// existe para enseñar—, pero no lo es para los artefactos internos de la
    /// gestión: el hilo de correo con la contratista y el historial de lo que
    /// se le ha reclamado no son contenido de portal.
    ///
    /// Dicho de otra forma: <c>ObtenerEmpresaIdsVisiblesAsync</c> responde
    /// "¿de qué Empresas puede ver datos?", y este responde "¿sobre qué
    /// Empresas opera?". Usar el primero como puerta de autorización de lo
    /// segundo es el error que este método evita.
    /// </summary>
    Task<IReadOnlyList<Guid>?> ObtenerEmpresaIdsParaGestionAsync(CancellationToken cancellationToken = default);
    Task<IReadOnlyList<Guid>?> ObtenerSubcontrataIdsVisiblesAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Las Subcontratas visibles <b>desde el lado de gestión CAE</b> — mismo
    /// contrato que <see cref="ObtenerEmpresaIdsParaGestionAsync"/>, para el
    /// mismo motivo: la cartera de Subcontratas también se DERIVA de la de
    /// Clientes (ver <c>ObtenerSubcontrataIdsVisiblesAsync</c>), así que a un
    /// contacto de una empresa cliente externa le salen ahí las subcontratas
    /// de su propio Cliente. Para LEER su documentación eso es correcto; para
    /// un artefacto interno de gestión —la credencial de acceso a su portal
    /// (REC-159) y los siete comandos de escritura de Subcontrata (REC-172,
    /// gemelo de REC-149 en Empresa: alta, edición, cambio de nivel de
    /// servicio, baja individual y en lote, y las verificaciones externas)—
    /// no lo es. No confundir con la vista de supervisión (checklist de
    /// cumplimiento documental): esa se midió al cerrar REC-159 y se queda en
    /// el alcance de LECTURA a propósito, por ser justo la documentación que
    /// el portal existe para enseñar.
    /// </summary>
    Task<IReadOnlyList<Guid>?> ObtenerSubcontrataIdsParaGestionAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// El mismo alcance de gestión que <see cref="ObtenerSubcontrataIdsParaGestionAsync"/>, para una
    /// Subcontrata <b>eliminada</b>: esa lista se deriva de las Empresas vivas y nunca contiene la
    /// fila que <c>RestaurarSubcontrataCommand</c> quiere devolver. Decide por las mismas
    /// coordenadas —rol, cartera y Relaciones Empresariales vigentes, que la baja no toca— sin
    /// pasar por la Empresa. No comprueba que el id sea de una Subcontrata ni de este Tenant: eso
    /// es del comando.
    /// </summary>
    Task<bool> SubcontrataEliminadaParaGestionVisibleAsync(Guid subcontrataId, CancellationToken cancellationToken = default);

    /// <summary>
    /// El mismo alcance que <see cref="ObtenerVehiculoIdsVisiblesAsync"/> para un Vehículo eliminado,
    /// a partir de sus coordenadas persistidas. El comando comprueba que existe, está eliminado
    /// y pertenece al Tenant actual.
    /// </summary>
    Task<bool> VehiculoEliminadoVisibleAsync(Guid? empresaId, Guid? empresaSubcontratistaId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Trabajadores con al menos una Asignación activa a un Centro visible y, para un Gestor o
    /// Coordinador CAE con cartera, además toda la plantilla de la Empresa propia del Tenant aunque
    /// no tenga ninguna Asignación. Lo usan los listados y los selectores con alcance
    /// <c>AlcanceSelectorTrabajadores.Cartera</c>; los selectores de base general del Tenant no
    /// pasan por aquí (ver <c>AlcanceSelectorTrabajadores</c>).
    /// </summary>
    Task<IReadOnlyList<Guid>?> ObtenerTrabajadorIdsVisiblesAsync(CancellationToken cancellationToken = default);

    /// <summary>Vehículos de una Empresa/Subcontrata visible — listados y selectores.</summary>
    Task<IReadOnlyList<Guid>?> ObtenerVehiculoIdsVisiblesAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// True si <paramref name="conexionIntegracionId"/> no es un buzón
    /// personal de un gestor (<c>ConexionIntegracion.GestorPropietarioId</c>
    /// null), o si lo es, el usuario actual es su propio dueño. Distinto eje
    /// de autorización que el resto de esta interfaz (cartera de Cliente):
    /// esto es propiedad de un recurso, no pertenencia a una cartera — por
    /// eso no tiene excepción de rol, ni Administrador ve por defecto el
    /// correo personal de otro gestor por aquí (para eso está la gestión
    /// explícita de /integraciones). Una conexión que no se puede leer en el
    /// Tenant actual (inexistente, de otro Tenant o eliminada) no es visible:
    /// falla en cerrado.
    /// </summary>
    Task<bool> ConexionIntegracionVisibleAsync(Guid conexionIntegracionId, CancellationToken cancellationToken = default);
}
