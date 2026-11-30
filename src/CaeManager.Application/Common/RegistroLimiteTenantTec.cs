namespace CaeManager.Application.Common;

/// <summary>
/// Qué Commands cierra D3 al Tenant TEC participante sin línea Outbound vigente (decisiones de Chris del 2026-11-19,
/// DN-4 y DN-7). Lo consume <see cref="LimiteTenantTecBehavior{TRequest,TResponse}"/>. Las claves son tipos o
/// subnamespaces relativos a <c>CaeManager.Application</c>, como en el registro de módulos, para que el registro no dependa
/// en compilación de cada área; <c>LimiteTenantTecBehaviorTests.Cada_clave_del_registro_nombra_al_menos_un_Command</c>
/// exige que cada clave case con al menos un Command, de modo que un renombrado da rojo en vez de abrir en silencio. La
/// clasificación de todos los Commands (cerrado aquí, cerrado en su handler, abierto con su motivo o no aplica) está
/// congelada en <c>tests/CaeManager.Architecture.Tests/Datos/LimiteTenantTecClasificacion.txt</c>.
///
/// <para>
/// <b>Cerrados en su handler</b>, porque el Tenant beneficiario no es el Tenant activo o depende de los datos: las altas de
/// Asignaciones de Cartera (solicitar y aceptar una incorporación, proponer y aceptar un apoyo, «Asignar empresas», el alta
/// de un Gestor CAE con cartera y el traspaso al desactivar), que deciden por el Tenant beneficiario de cada cartera; la
/// tarifa del Operador CAE (F-6), que decide por el Tenant de origen del Operador CAE; y la edición y la restauración de una
/// Empresa o de una Subcontrata, que solo se cierran si añaden o devuelven Relaciones Empresariales con Clientes
/// empresariales. Desde la ronda 3
/// (EP-4: sin Producto Contratado P no hay Operador CAE), todas las vías que hacen de un Tenant el Operador CAE de otro
/// deciden también por el Tenant de origen de ese Operador CAE: las altas de cartera de arriba, la delegación, el alta del
/// Tenant propietario de un Operador CAE externo, el alta de un cliente delegante y el Encargo de administración.
/// </para>
///
/// <para>
/// <b>Cerradas sin línea</b> (<see cref="CerradasSinLinea"/>, además de todo Outbound: ver abajo): el alta de Centros, el alta de Clientes empresariales y las
/// delegaciones (DN-4), con sus restauraciones y reactivaciones (DN-7), lo que el Tenant TEC sin línea Outbound no es
/// (Operador CAE: la acreditación frente a plataformas CAE de los canales de un Centro y
/// de un Cliente empresarial) y las importaciones, que crean Centros y Clientes empresariales sin pasar por sus Commands.
/// Las bajas quedan abiertas (DN-7): eliminar un Centro, un Cliente empresarial o un canal, desactivar una delegación,
/// revocar una asignación o retirar un encargo. El alta de una Empresa o de una Subcontrata solo se cierra si la relaciona
/// con Clientes empresariales (<see cref="ILimiteTenantTecSegunDatos"/>; la Empresa propia y la Subcontrata sin Clientes
/// empresariales siguen abiertas), y su edición, si le añade uno (<c>EditarEmpresaCommandHandler</c>,
/// <c>EditarSubcontrataCommandHandler</c>).
/// </para>
///
/// <para>
/// <b>Abiertas al Tenant TEC por decisión</b> (<see cref="AbiertasAlTenantTec"/>): áreas de Outbound que el Tenant TEC
/// conserva aunque no tenga línea Outbound. Subcontratas, por D5 (DECISION_LOG del 2026-11-19, «Pantallas de Inbound y
/// Outbound: rutas mixtas, rótulos y capacidades del Tenant TEC»: «se le abre», EP-3 y tarjeta 23): la lista, la ficha y
/// sus Commands y Queries. Ninguna clave de <see cref="CerradasSinLinea"/> puede caer dentro de ellas. Lo que D5 abre no
/// incluye la Relación Empresarial de una Subcontrata con un Cliente empresarial: EP-4 deja al Tenant TEC «sin Clientes
/// empresariales propios fuera de un ContratoAcceso» y la Subcontrata no puede servir de línea Outbound sin pagar. Esa
/// Relación Empresarial sigue cerrada por D3 (EP-4, la interpretación escrita en su diseño de Negocio) y sus restauraciones por
/// DN-7, con la misma regla y el mismo error que
/// en Empresas: por datos en <c>CrearSubcontrataCommand</c> (<see cref="ILimiteTenantTecSegunDatos"/>, como
/// <c>CrearEmpresaCommand</c>) y en el handler en <c>EditarSubcontrataCommandHandler</c> y
/// <c>RestaurarSubcontrataCommandHandler</c> (como la edición y la restauración de una Empresa). No pueden ir en
/// <see cref="CerradasSinLinea"/> porque cerrarían el Command entero dentro de un área abierta.
/// </para>
///
/// <para>
/// Efecto en tiempo de ejecución: antes de D5 las Subcontratas estaban en <see cref="PendientesDeDecision"/>, que tampoco
/// las cerraba, así que pasarlas a <see cref="AbiertasAlTenantTec"/> no cambia por sí solo lo que se ejecuta; lo único que
/// cambia en ejecución son los tres cierres de arriba sobre la Relación Empresarial con Clientes empresariales. Abrirlas al
/// Tenant TEC no las abre al Tenant solo Inbound: <c>PeticionDeOutbound</c> las sigue clasificando como Outbound y la
/// guarda por servicio se las cierra con su propia condición, que es otra. Ni <c>PaginaDeOutbound</c> ni el menú miran el
/// marcador del Tenant TEC, así que la página y su entrada del menú tampoco se le cierran.
/// </para>
///
/// <para>
/// <b>Pendientes de decisión</b> (<see cref="PendientesDeDecision"/>): no se cierran ni se abren; siguen como hoy (abiertas
/// en Application y en Web para el Tenant TEC: <c>PaginaDeOutbound</c> no lo mira). Comunicaciones espera a DN-5.
/// </para>
///
/// <para>
/// <b>Todo Outbound (DN-4, opción a del § 3 de D3)</b>. Además de la lista explícita, se cierran todos los Commands de las
/// peticiones de Outbound (<see cref="CierraPorAreaDeOutbound"/>, sobre <c>PeticionDeOutbound.Es</c>, la misma
/// clasificación que cierra al Tenant solo Inbound): Visitas, Gestiones, Incidencias, Proyectos, Reclamaciones, Asistente IA
/// (también el plan que ejecuta; sus Commands anidados vuelven a pasar por aquí), Contactos, Blindaje42, Reportes,
/// Vigilancia normativa y la acreditación frente a plataformas CAE con sus conexiones (la de la extensión del navegador va en
/// la lista explícita). Quedan fuera las Subcontratas (<see cref="AbiertasAlTenantTec"/>), Comunicaciones
/// (<see cref="PendientesDeDecision"/>), las bajas de DN-7 (<see cref="BajasAbiertasDeOutbound"/>), los actos globales del
/// Actor de Plataforma TALVEG (<see cref="ActosGlobalesDePlataforma"/>), el autoservicio (la preferencia del panel), lo de
/// Inbound y lo que
/// <c>PeticionDeOutbound</c> deja en Facturación (la tarifa del Operador CAE, que se cierra en su handler, y la reapertura
/// del mes). Las lecturas de DN-8 (<c>ICriterioDeOutbound</c> en el alcance y en las páginas) todavía no miran esta
/// condición: <c>ICriterioDeOutbound</c> solo cierra al Tenant solo Inbound, que es otra.
/// </para>
/// </summary>
public static class RegistroLimiteTenantTec
{
    private const string Raiz = "CaeManager.Application.";

    /// <summary>Tipos o subnamespaces de Commands cerrados al Tenant TEC participante sin línea Outbound vigente.</summary>
    public static readonly IReadOnlyList<string> CerradasSinLinea =
    [
        // Centros (EP-4 «sin Centros propios»): alta y restauración; los canales de acceso a plataformas CAE, salvo la baja.
        "Centros.Commands.CrearCentro",
        "Centros.Commands.RestaurarCentro",
        "Centros.Commands.CrearCanalGestion",
        "Centros.Commands.EditarCanalGestion",
        "Centros.Commands.MarcarCanalGestionPrincipal",

        // Clientes empresariales (EP-4; el área es de Outbound): todo salvo las bajas.
        "Clientes.Commands.CrearCliente",
        "Clientes.Commands.RestaurarCliente",
        "Clientes.Commands.EditarCliente",
        "Clientes.Commands.ReasignarEjecutivoCliente",
        "Clientes.Commands.GuardarPlataformaCaeCliente",
        "Clientes.Commands.GuardarAccesoPlataformaCae",

        // Delegaciones, Asignación de Operación y Operador CAE externo (EP-4 «sin gestión de la CAE de terceros»).
        "Tenants.Commands.CrearDelegacionTenant",
        "Tenants.Commands.ReactivarDelegacionTenant",
        "Tenants.Commands.CrearAsignacionOperadorDelegado",
        "Tenants.Commands.RegistrarEncargoAdministracion",

        // Importaciones (área de Outbound): crean Centros, Clientes empresariales y Empresas sin sus Commands.
        "Importacion.Commands",

        // Acreditación desde la extensión del navegador (diseño de D3, § 1.4): confirmar y deshacer la subida cambian el
        // estado de la acreditación igual que MarcarAcreditacionSubida, pero PeticionDeOutbound no los cuenta como Outbound
        // (su namespace no está en sus excepciones), así que el cierre por área no los ve.
        "Documentos.Commands.ConfirmarSubidaDesdeExtension",
    ];

    /// <summary>
    /// Fuera de D3 hasta su decisión: ni se cierran ni se abren. Cada entrada cita la decisión que la resolverá, y se
    /// retira de aquí al cerrarla.
    /// </summary>
    public static readonly IReadOnlyDictionary<string, string> PendientesDeDecision = new Dictionary<string, string>
    {
        ["Comunicaciones"] = "DN-5 (Comunicaciones del Tenant TEC sin línea Outbound)",
    };

    /// <summary>
    /// Áreas o subnamespaces de Outbound abiertos al Tenant TEC sin línea Outbound vigente por una decisión, con la decisión
    /// que los abre. Nada de <see cref="CerradasSinLinea"/> puede caer dentro; lo que dentro de ellas siga cerrado por D3 se
    /// cierra por datos (<see cref="ILimiteTenantTecSegunDatos"/>) o en su handler.
    /// </summary>
    public static readonly IReadOnlyDictionary<string, string> AbiertasAlTenantTec = new Dictionary<string, string>
    {
        ["Subcontratas"] = "D5 (Subcontratas abiertas al Tenant TEC; DECISION_LOG 2026-11-19)",
    };

    /// <summary>
    /// Las bajas de las áreas de Outbound que DN-7 deja abiertas. DN-7 acepta la recomendación del diseño de D3: «se permiten
    /// las bajas, la desactivación y la revocación; se deniegan las altas, la restauración y la reactivación». Aquí cuenta lo
    /// que solo retira algo que ya existía: eliminar o descartar un registro; desactivarlo (cancelar una Visita, cerrar un
    /// Proyecto); o retirar una relación o una asignación (quitar un Trabajador de una Visita, quitar un requisito de un
    /// Proyecto, desasignar un técnico, retirar la conexión con una plataforma CAE). Nada de lo que da de alta, edita, marca,
    /// restaura, reabre o reactiva entra. Se declaran por tipo, nunca por prefijo del nombre, para que un Command nuevo que se
    /// llame «Eliminar…» no quede abierto sin que nadie lo decida. Las bajas del Núcleo de EP-4 (Centros, canales,
    /// delegaciones, asignaciones, encargos) no están aquí porque ninguna clave de <see cref="CerradasSinLinea"/> las nombra y
    /// no son peticiones de Outbound.
    /// </summary>
    public static readonly IReadOnlyList<string> BajasAbiertasDeOutbound =
    [
        // Clientes empresariales: la baja de uno o de varios (ya abiertas antes: el registro no las nombraba).
        "Clientes.Commands.EliminarCliente.EliminarClienteCommand",
        "Clientes.Commands.EliminarClientes.EliminarClientesCommand",

        // Agenda de contactos.
        "Contactos.Commands.EliminarContactoAgenda.EliminarContactoAgendaCommand",

        // Gestiones, Incidencias y Proyectos: la baja del registro.
        "Gestiones.Commands.EliminarGestion.EliminarGestionCommand",
        "Incidencias.Commands.EliminarIncidencia.EliminarIncidenciaCommand",
        "Incidencias.Commands.EliminarIncidencias.EliminarIncidenciasCommand",
        "Proyectos.Commands.EliminarProyecto.EliminarProyectoCommand",

        // Proyectos: cerrarlo es su desactivación (reabrirlo, ReabrirProyectoCommand, se cierra); desasignar un técnico y
        // quitar un requisito de un evento retiran una asignación y una relación.
        "Proyectos.Commands.CerrarProyecto.CerrarProyectoCommand",
        "Proyectos.Commands.DesasignarTecnicoProyecto.DesasignarTecnicoProyectoCommand",
        "Proyectos.Commands.RequisitosEvento.QuitarRequisitoEventoCommand",

        // Visitas: no tienen eliminación; cancelar es su desactivación (reactivarla, ReactivarVisitaCommand, se cierra).
        // Quitar un Trabajador de una Visita retira una relación.
        "Visitas.Commands.CancelarVisita.CancelarVisitaCommand",
        "Visitas.Commands.CancelarVisitas.CancelarVisitasCommand",
        "Visitas.Commands.QuitarTrabajadorDeVisita.QuitarTrabajadorDeVisitaCommand",

        // Asistente IA: descartar una tarea, o un paso, sin ejecutarlo.
        "AsistenteIa.Tareas.Commands.DescartarTareaAsistenteCommand",

        // Acreditación frente a plataformas CAE: retirar la conexión con una plataforma.
        "Integraciones.Commands.RetirarConexionPlataformaCae.RetirarConexionPlataformaCaeCommand",
    ];

    /// <summary>
    /// Commands de las áreas de Outbound que son actos globales del Actor de Plataforma TALVEG: su handler exige
    /// <c>PuedeGlobalmenteAsync</c> y lo que cambian (el catálogo de proveedores de plataformas CAE, los avisos de revisión
    /// normativa) no pertenece a ningún Tenant, así que no tienen Tenant beneficiario que cerrar. El diseño de D3 (§ 1.3)
    /// trata esta clase de acto como «No: acto del Actor de Plataforma TALVEG», igual que <c>CrearClienteDeleganteCommand</c>
    /// o <c>AbrirAccesoSoporteCommand</c>. Se declaran por tipo.
    /// </summary>
    public static readonly IReadOnlyList<string> ActosGlobalesDePlataforma =
    [
        "Integraciones.Commands.CambiarActivoProveedorPlataforma.CambiarActivoProveedorPlataformaCommand",
        "Integraciones.Commands.CambiarConectorApiProveedorPlataforma.CambiarConectorApiProveedorPlataformaCommand",
        "VigilanciaNormativa.Commands.MarcarAvisoRevisionNormativaRevisado.MarcarAvisoRevisionNormativaRevisadoCommand",
    ];

    /// <summary>
    /// Si <paramref name="tipoComando"/> se cierra al Tenant TEC participante sin línea Outbound vigente: está en
    /// <see cref="CerradasSinLinea"/> o es un Command de Outbound que DN-4 cierra (<see cref="CierraPorAreaDeOutbound"/>).
    /// </summary>
    public static bool CierraSinLinea(Type tipoComando) =>
        Relativo(tipoComando) is { } relativo
        && (CerradasSinLinea.Any(clave => Casa(relativo, clave)) || CierraPorAreaDeOutbound(tipoComando));

    /// <summary>
    /// DN-4 (a), «todo Outbound»: un Command de una petición de Outbound (<see cref="PeticionDeOutbound.Es"/>, la misma
    /// clasificación que cierra al Tenant solo Inbound) se cierra salvo que una decisión lo deje abierto: las áreas abiertas
    /// al Tenant TEC (<see cref="AbiertasAlTenantTec"/>, D5), lo pendiente (<see cref="PendientesDeDecision"/>, DN-5), las
    /// bajas (<see cref="BajasAbiertasDeOutbound"/>, DN-7), los actos globales del Actor de Plataforma TALVEG
    /// (<see cref="ActosGlobalesDePlataforma"/>) y lo que el § 3 de D3 deja pasar siempre: el autoservicio
    /// (<see cref="IComandoDeAutoservicio"/>, datos del propio usuario) y lo de Inbound (<see cref="IComandoInbound"/>).
    /// </summary>
    public static bool CierraPorAreaDeOutbound(Type tipoComando) =>
        Relativo(tipoComando) is { } relativo
        && PeticionDeOutbound.Es(tipoComando)
        && !typeof(IComandoDeAutoservicio).IsAssignableFrom(tipoComando)
        && !typeof(IComandoInbound).IsAssignableFrom(tipoComando)
        && !AbiertasAlTenantTec.Keys.Any(clave => Casa(relativo, clave))
        && !PendientesDeDecision.Keys.Any(clave => Casa(relativo, clave))
        && !BajasAbiertasDeOutbound.Any(clave => Casa(relativo, clave))
        && !ActosGlobalesDePlataforma.Any(clave => Casa(relativo, clave));

    /// <summary>Si <paramref name="tipoComando"/> está en <see cref="ActosGlobalesDePlataforma"/>.</summary>
    public static bool EsActoGlobalDePlataforma(Type tipoComando) =>
        Relativo(tipoComando) is { } relativo && ActosGlobalesDePlataforma.Any(clave => Casa(relativo, clave));

    /// <summary>Si <paramref name="tipoComando"/> está en <see cref="PendientesDeDecision"/>.</summary>
    public static bool EstaPendiente(Type tipoComando) =>
        Relativo(tipoComando) is { } relativo && PendientesDeDecision.Keys.Any(clave => Casa(relativo, clave));

    /// <summary>Si <paramref name="tipoPeticion"/> está en <see cref="AbiertasAlTenantTec"/>.</summary>
    public static bool EstaAbiertaAlTenantTec(Type tipoPeticion) =>
        Relativo(tipoPeticion) is { } relativo && AbiertasAlTenantTec.Keys.Any(clave => Casa(relativo, clave));

    /// <summary>Si <paramref name="tipoComando"/> es una de <see cref="BajasAbiertasDeOutbound"/>.</summary>
    public static bool EsBajaAbiertaDeOutbound(Type tipoComando) =>
        Relativo(tipoComando) is { } relativo && BajasAbiertasDeOutbound.Any(clave => Casa(relativo, clave));

    /// <summary>
    /// El nombre del tipo, o del tipo que lo contiene si está anidado, relativo a <c>CaeManager.Application</c>; <c>null</c>
    /// si no es de Application.
    /// </summary>
    private static string? Relativo(Type tipo)
    {
        var raiz = tipo;
        while (raiz.DeclaringType is { } contenedor)
            raiz = contenedor;

        return raiz.FullName is { } nombre && nombre.StartsWith(Raiz, StringComparison.Ordinal) ? nombre[Raiz.Length..] : null;
    }

    /// <summary>Si el nombre <paramref name="relativo"/> es la clave o está debajo de ella.</summary>
    public static bool Casa(string relativo, string clave) =>
        relativo == clave || relativo.StartsWith(clave + ".", StringComparison.Ordinal);
}

/// <summary>
/// Un Command que D3 solo cierra según sus datos: <see cref="AbreLoCerradoAlTenantTec"/> dice si esta petición concreta
/// hace algo de <see cref="RegistroLimiteTenantTec.CerradasSinLinea"/> (p. ej. una Empresa nueva relacionada con
/// Clientes empresariales). Lo lee <see cref="LimiteTenantTecBehavior{TRequest,TResponse}"/>.
/// </summary>
public interface ILimiteTenantTecSegunDatos
{
    bool AbreLoCerradoAlTenantTec { get; }
}

/// <summary>
/// Un Command que actúa sobre una <c>DelegacionTenant</c> (entidad legacy de la vía heredada de la Asignación de Operación:
/// deuda terminológica) cuyo Tenant beneficiario, su <c>TenantClienteId</c>, puede no ser el Tenant activo.
/// <see cref="LimiteTenantTecBehavior{TRequest,TResponse}"/> la lee y aplica el límite también a ese Tenant y al Tenant de
/// origen de su Operador CAE (<c>TenantConsultoraId</c>, EP-4); si no la encuentra, deniega.
/// </summary>
public interface IComandoSobreDelegacionTenant
{
    Guid DelegacionTenantId { get; }
}
