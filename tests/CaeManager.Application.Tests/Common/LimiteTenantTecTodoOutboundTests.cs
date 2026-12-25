using System.Reflection;
using System.Runtime.CompilerServices;
using CaeManager.Application.Comercial.LineaOutbound;
using CaeManager.Application.Common;
using CaeManager.Application.Documentos;
using CaeManager.Application.Tests.Comercial;
using CaeManager.Application.Tests.Configuracion;
using CaeManager.Domain.Common;
using CaeManager.Domain.Tenants;
using FluentAssertions;
using MediatR;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace CaeManager.Application.Tests.Common;

/// <summary>
/// D3, DN-4 opción (a) («todo Outbound», decisión de Chris del 2026-11-19): <see cref="LimiteTenantTecBehavior{TRequest,TResponse}"/>
/// cierra al Tenant TEC participante sin línea Outbound vigente todos los Commands de las peticiones de Outbound
/// (<see cref="PeticionDeOutbound.Es"/>), no solo la lista explícita de <see cref="RegistroLimiteTenantTec.CerradasSinLinea"/>.
/// Quedan abiertas las bajas de DN-7, las Subcontratas (D5), Comunicaciones (DN-5), los actos globales del Actor de
/// Plataforma TALVEG, el autoservicio y lo de Inbound.
///
/// <para>
/// Las listas se escriben a mano, aparte del registro: si alguien saca un Command del cierre, añade una baja o mueve un área,
/// la igualdad exacta da rojo (mutaciones «sacar un Command del cierre» y «abrir una baja nueva sin decidirlo»). La matriz
/// compone las dos guardas del pipeline en su orden real con el servicio de verdad del límite
/// (<see cref="OutboundCerradoTenantTecService"/>): marcador × estado de la línea × papel × clase de Command.
/// </para>
/// </summary>
public class LimiteTenantTecTodoOutboundTests
{
    private const string Raiz = "CaeManager.Application.";

    /// <summary>
    /// Los Commands de Outbound que DN-4 cierra por área (<see cref="RegistroLimiteTenantTec.CierraPorAreaDeOutbound"/>),
    /// por nombre completo relativo a <c>CaeManager.Application</c>.
    /// </summary>
    private static readonly string[] NombresCerradosPorArea =
    [
        "AsistenteIa.Edicion.CompletarPlanTareaAsistenteCommand",
        "AsistenteIa.Edicion.EjecutarPlanTareaAsistenteCommand",
        "AsistenteIa.Tareas.Commands.ActualizarPasoTareaAsistenteCommand",
        "AsistenteIa.Tareas.Commands.AgregarTurnoTareaAsistenteCommand",
        "AsistenteIa.Tareas.Commands.ConfirmarPlanTareaAsistenteCommand",
        "AsistenteIa.Tareas.Commands.CrearTareaAsistenteCommand",
        "AsistenteIa.Tareas.Commands.GuardarPlanTareaAsistenteCommand",
        "AsistenteIa.Tareas.Commands.ProponerPlanDeTareaAsistenteCommand",
        "Blindaje42.Commands.RegistrarRespuestaCertificacionTgss.RegistrarRespuestaCertificacionTgssCommand",
        "Blindaje42.Commands.SolicitarCertificacionTgss.SolicitarCertificacionTgssCommand",
        "Clientes.Commands.CrearCliente.CrearClienteCommand",
        "Clientes.Commands.EditarCliente.EditarClienteCommand",
        "Clientes.Commands.GuardarAccesoPlataformaCae.GuardarAccesoPlataformaCaeCommand",
        "Clientes.Commands.GuardarPlataformaCaeCliente.GuardarPlataformaCaeClienteCommand",
        "Clientes.Commands.ReasignarEjecutivoCliente.ReasignarEjecutivoClienteCommand",
        "Clientes.Commands.RestaurarCliente.RestaurarClienteCommand",
        "Contactos.Commands.FijarNotaContactoAgenda.FijarNotaContactoAgendaCommand",
        "Contactos.Commands.GuardarContactoAgenda.GuardarContactoAgendaCommand",
        "Documentos.Commands.CambiarEstadoAcreditacionEnCentro.CambiarEstadoAcreditacionEnCentroCommand",
        "Documentos.Commands.CambiarEstadoAcreditacionEnCentro.DeshacerCambioEstadoAcreditacionCommand",
        "Documentos.Commands.ConfirmarVigenciaAcreditacion.ConfirmarVigenciaAcreditacionCommand",
        "Documentos.Commands.MarcarAcreditacionAceptada.MarcarAcreditacionAceptadaCommand",
        "Documentos.Commands.MarcarAcreditacionNoRequerida.MarcarAcreditacionNoRequeridaCommand",
        "Documentos.Commands.MarcarAcreditacionPendienteDeSubir.MarcarAcreditacionPendienteDeSubirCommand",
        "Documentos.Commands.MarcarAcreditacionRechazada.MarcarAcreditacionRechazadaCommand",
        "Documentos.Commands.MarcarAcreditacionSubida.MarcarAcreditacionSubidaCommand",
        "Documentos.Commands.RestaurarAnotacionAcreditacion.RestaurarAnotacionAcreditacionCommand",
        "Gestiones.Commands.CompletarGestion.CompletarGestionCommand",
        "Gestiones.Commands.CrearGestionesParaTrabajador.CrearGestionesParaTrabajadorCommand",
        "Gestiones.Commands.RestaurarGestion.RestaurarGestionCommand",
        "Importacion.Commands.EjecutarImportacion.EjecutarImportacionCommand",
        "Importacion.Commands.EjecutarImportacionCombinada.EjecutarImportacionCombinadaCommand",
        "Importacion.Commands.EjecutarImportacionMaestra.EjecutarImportacionMaestraCommand",
        "Importacion.Commands.EjecutarImportacionMaestra.PrevisualizarImportacionMaestraCommand",
        "Importacion.Commands.RegistrarHistorialImportacion.RegistrarHistorialImportacionCommand",
        "Incidencias.Commands.CrearIncidencia.CrearIncidenciaCommand",
        "Incidencias.Commands.EditarIncidencia.EditarIncidenciaCommand",
        "Incidencias.Commands.MarcarResueltaIncidencia.MarcarResueltaIncidenciaCommand",
        "Integraciones.Commands.GuardarConexionPlataformaCae.GuardarConexionPlataformaCaeCommand",
        "Proyectos.Commands.ActualizarProyecto.ActualizarProyectoCommand",
        "Proyectos.Commands.AsignarTecnicoProyecto.AsignarTecnicoProyectoCommand",
        "Proyectos.Commands.CrearProyecto.CrearProyectoCommand",
        "Proyectos.Commands.ReabrirProyecto.ReabrirProyectoCommand",
        "Proyectos.Commands.RequisitosEvento.AnadirRequisitoEventoCommand",
        "Proyectos.Commands.RequisitosEvento.GuardarPlantillaRequisitosEventoCommand",
        "Proyectos.Commands.RestaurarProyecto.RestaurarProyectoCommand",
        "Reclamaciones.Commands.EnviarReclamacion.EnviarReclamacionCommand",
        "Reclamaciones.Commands.EnviarReclamacionEmpresa.EnviarReclamacionEmpresaCommand",
        "Reclamaciones.Commands.EnviarReclamacionEmpresaEmpleadora.EnviarReclamacionEmpresaEmpleadoraCommand",
        "Reclamaciones.Commands.PrepararVistaPreviaReclamacion.PrepararVistaPreviaReclamacionCommand",
        "Reportes.Commands.RegistrarHistorialInforme.RegistrarHistorialInformeCommand",
        "Visitas.Commands.AnadirTrabajadorAVisita.AnadirTrabajadorAVisitaCommand",
        "Visitas.Commands.CrearVisita.CrearVisitaCommand",
        "Visitas.Commands.EditarContactoVisita.EditarContactoVisitaCommand",
        "Visitas.Commands.EditarVisita.EditarVisitaCommand",
        "Visitas.Commands.EnviarPaqueteAcreditacionVisita.EnviarPaqueteAcreditacionVisitaCommand",
        "Visitas.Commands.MarcarDocumentacionGestionada.MarcarDocumentacionGestionadaCommand",
        "Visitas.Commands.MarcarNotificadoCliente.MarcarNotificadoClienteCommand",
        "Visitas.Commands.QuitarMarcaDocumentacionGestionada.QuitarMarcaDocumentacionGestionadaCommand",
        "Visitas.Commands.ReabrirExpedienteVisita.ReabrirExpedienteVisitaCommand",
        "Visitas.Commands.ReactivarVisita.ReactivarVisitaCommand",
    ];

    /// <summary>Las bajas de Outbound que DN-7 deja abiertas (<see cref="RegistroLimiteTenantTec.BajasAbiertasDeOutbound"/>).</summary>
    private static readonly string[] NombresBajasAbiertas =
    [
        "AsistenteIa.Tareas.Commands.DescartarTareaAsistenteCommand",
        "Clientes.Commands.EliminarCliente.EliminarClienteCommand",
        "Clientes.Commands.EliminarClientes.EliminarClientesCommand",
        "Contactos.Commands.EliminarContactoAgenda.EliminarContactoAgendaCommand",
        "Gestiones.Commands.EliminarGestion.EliminarGestionCommand",
        "Incidencias.Commands.EliminarIncidencia.EliminarIncidenciaCommand",
        "Incidencias.Commands.EliminarIncidencias.EliminarIncidenciasCommand",
        "Integraciones.Commands.RetirarConexionPlataformaCae.RetirarConexionPlataformaCaeCommand",
        "Proyectos.Commands.CerrarProyecto.CerrarProyectoCommand",
        "Proyectos.Commands.DesasignarTecnicoProyecto.DesasignarTecnicoProyectoCommand",
        "Proyectos.Commands.EliminarProyecto.EliminarProyectoCommand",
        "Proyectos.Commands.RequisitosEvento.QuitarRequisitoEventoCommand",
        "Visitas.Commands.CancelarVisita.CancelarVisitaCommand",
        "Visitas.Commands.CancelarVisitas.CancelarVisitasCommand",
        "Visitas.Commands.QuitarTrabajadorDeVisita.QuitarTrabajadorDeVisitaCommand",
    ];

    /// <summary>Los actos globales del Actor de Plataforma TALVEG (<see cref="RegistroLimiteTenantTec.ActosGlobalesDePlataforma"/>).</summary>
    private static readonly string[] NombresActosGlobales =
    [
        "Integraciones.Commands.CambiarActivoProveedorPlataforma.CambiarActivoProveedorPlataformaCommand",
        "Integraciones.Commands.CambiarConectorApiProveedorPlataforma.CambiarConectorApiProveedorPlataformaCommand",
        "VigilanciaNormativa.Commands.MarcarAvisoRevisionNormativaRevisado.MarcarAvisoRevisionNormativaRevisadoCommand",
    ];

    public static readonly TheoryData<string> CerradosPorArea = new(NombresCerradosPorArea);
    public static readonly TheoryData<string> BajasAbiertas = new(NombresBajasAbiertas);

    private static readonly List<Type> Commands = typeof(ICommandBase).Assembly.GetTypes()
        .Where(t => t is { IsAbstract: false, IsInterface: false, IsGenericTypeDefinition: false }
                    && typeof(ICommandBase).IsAssignableFrom(t))
        .ToList();

    private static string Relativo(Type t) => t.FullName![Raiz.Length..];

    private static Type Tipo(string relativo) =>
        typeof(ICommandBase).Assembly.GetType(Raiz + relativo)
        ?? throw new InvalidOperationException($"{relativo} no existe: el test nombra un Command que ya no está.");

    // ───────────── el inventario ─────────────

    [Fact]
    public void El_cierre_por_area_de_Outbound_es_exactamente_la_lista()
    {
        Commands.Should().HaveCountGreaterThan(250, "control positivo: el detector ve los Commands de Application");

        Commands.Where(RegistroLimiteTenantTec.CierraPorAreaDeOutbound).Select(Relativo)
            .Should().BeEquivalentTo(NombresCerradosPorArea,
                "DN-4 (a): todo Outbound se cierra; un Command nuevo de Outbound entra en esta lista, o en una baja decidida, "
                + "en el mismo commit");
    }

    [Fact]
    public void Las_bajas_abiertas_son_exactamente_la_lista_y_son_de_Outbound()
    {
        RegistroLimiteTenantTec.BajasAbiertasDeOutbound.Should().BeEquivalentTo(NombresBajasAbiertas,
            "DN-7: solo las bajas decididas quedan abiertas; una baja nueva es una decisión que se escribe a mano");

        foreach (var baja in NombresBajasAbiertas.Select(Tipo))
        {
            PeticionDeOutbound.Es(baja).Should().BeTrue($"{baja.Name} es una baja de Outbound, no del Núcleo");
            typeof(ICommandBase).IsAssignableFrom(baja).Should().BeTrue();
        }
    }

    [Fact]
    public void Los_actos_globales_del_Actor_de_Plataforma_son_exactamente_la_lista_y_no_se_cierran()
    {
        RegistroLimiteTenantTec.ActosGlobalesDePlataforma.Should().BeEquivalentTo(NombresActosGlobales,
            "solo los actos sin Tenant beneficiario (catálogo de plataforma, avisos normativos) quedan fuera del límite");

        foreach (var acto in NombresActosGlobales.Select(Tipo))
        {
            PeticionDeOutbound.Es(acto).Should().BeTrue($"{acto.Name} está en un área de Outbound");
            RegistroLimiteTenantTec.CierraSinLinea(acto).Should().BeFalse(acto.Name);
        }
    }

    [Fact]
    public void Todo_cambio_de_estado_de_una_acreditacion_se_cierra()
    {
        // Diseño de D3, § 1.4: la acreditación frente a plataformas CAE se cierra entera, también la que llega desde la
        // extensión del navegador (que PeticionDeOutbound no cuenta como Outbound).
        var cambios = Commands.Where(typeof(ICambiaEstadoDeAcreditacion).IsAssignableFrom).ToList();
        cambios.Should().HaveCountGreaterThanOrEqualTo(10, "control positivo: el detector ve los cambios de estado");

        foreach (var cambio in cambios)
            RegistroLimiteTenantTec.CierraSinLinea(cambio).Should().BeTrue(Relativo(cambio));
    }

    [Fact]
    public void Todo_Command_de_Outbound_esta_cerrado_o_abierto_por_una_decision_con_nombre()
    {
        // Cada Command de Outbound cae en exactamente una casilla: cerrado (por el registro o por área), o abierto por D5,
        // DN-5, DN-7, por ser un acto global del Actor de Plataforma TALVEG, autoservicio o Inbound, o en Facturación (fuera de PeticionDeOutbound). Ninguno queda «sin razón».
        foreach (var comando in Commands.Where(PeticionDeOutbound.Es))
        {
            var casillas = new[]
            {
                RegistroLimiteTenantTec.CierraSinLinea(comando),
                RegistroLimiteTenantTec.EstaAbiertaAlTenantTec(comando),
                RegistroLimiteTenantTec.EstaPendiente(comando),
                RegistroLimiteTenantTec.EsBajaAbiertaDeOutbound(comando),
                RegistroLimiteTenantTec.EsActoGlobalDePlataforma(comando),
                typeof(IComandoDeAutoservicio).IsAssignableFrom(comando) || typeof(IComandoInbound).IsAssignableFrom(comando),
            };

            casillas.Count(c => c).Should().Be(1, $"{Relativo(comando)} cae en una sola casilla de D3");
        }
    }

    [Fact]
    public void Lo_que_PeticionDeOutbound_deja_en_Facturacion_no_se_cierra_por_area()
    {
        // FijarTarifasOperadorCaeCommand (F-6) se cierra en su handler; la reapertura del mes queda fuera de D3.
        foreach (var nombre in new[]
                 {
                     "Dashboard.TarifasOperadorCae.FijarTarifasOperadorCaeCommand",
                     "Dashboard.ReabrirMesCuadroDireccionCommand",
                 })
        {
            PeticionDeOutbound.Es(Tipo(nombre)).Should().BeFalse(nombre);
            RegistroLimiteTenantTec.CierraSinLinea(Tipo(nombre)).Should().BeFalse(nombre);
        }
    }

    // ───────────── el behavior, Command a Command ─────────────

    [Theory]
    [MemberData(nameof(CerradosPorArea))]
    public async Task Con_Outbound_cerrado_el_Command_de_Outbound_no_llega_al_handler(string comando)
    {
        var limite = OutboundCerradoTenantTecFijo.Cerrado();
        var (respuesta, llego) = await EjecutarSoloElLimite(comando, limite);

        llego.Should().BeFalse();
        respuesta!.Error!.Codigo.Should().Be(ErroresLimiteTenantTec.OutboundCerrado.Codigo);
        limite.Preguntados.Should().NotBeEmpty();
    }

    [Theory]
    [MemberData(nameof(CerradosPorArea))]
    public async Task Con_Outbound_abierto_el_Command_de_Outbound_llega_al_handler(string comando)
    {
        var (_, llego) = await EjecutarSoloElLimite(comando, OutboundCerradoTenantTecFijo.Abierto());

        llego.Should().BeTrue("con la línea Outbound vigente, o sin el marcador, nada cambia");
    }

    [Theory]
    [MemberData(nameof(BajasAbiertas))]
    public async Task Las_bajas_de_Outbound_pasan_sin_leer_la_base(string comando)
    {
        var limite = OutboundCerradoTenantTecFijo.Cerrado();
        var (_, llego) = await EjecutarSoloElLimite(comando, limite);

        llego.Should().BeTrue("DN-7: se permiten las bajas");
        limite.Preguntados.Should().BeEmpty();
    }

    [Fact]
    public async Task El_plan_del_Asistente_IA_y_los_Commands_que_envia_se_cierran_cada_uno()
    {
        // DN-4 cierra el plan entero (AsistenteIa es de Outbound). Los Commands que su handler envía por MediatR vuelven a
        // pasar por el pipeline: los de Outbound se cierran también por sí mismos, así el plan no abre lo que el área ya
        // cierra. Los de EP-3 (alta de Trabajador y su asignación) siguen abiertos fuera del plan; cerrar el plan entero
        // significa que el Asistente IA tampoco los da de alta, aunque el Tenant TEC sí pueda hacerlo a mano.
        var limite = OutboundCerradoTenantTecFijo.Cerrado();
        var (respuesta, llego) = await EjecutarSoloElLimite("AsistenteIa.Edicion.EjecutarPlanTareaAsistenteCommand", limite);

        llego.Should().BeFalse();
        respuesta!.Error!.Codigo.Should().Be(ErroresLimiteTenantTec.OutboundCerrado.Codigo);

        foreach (var anidado in new[]
                 {
                     "Centros.Commands.CrearCentro.CrearCentroCommand",
                     "Clientes.Commands.CrearCliente.CrearClienteCommand",
                     "Visitas.Commands.CrearVisita.CrearVisitaCommand",
                 })
            RegistroLimiteTenantTec.CierraSinLinea(Tipo(anidado)).Should().BeTrue(anidado);

        foreach (var anidado in new[]
                 {
                     "Trabajadores.Commands.CrearTrabajador.CrearTrabajadorCommand",
                     "Asignaciones.Commands.CrearAsignacion.CrearAsignacionCommand",
                 })
            RegistroLimiteTenantTec.CierraSinLinea(Tipo(anidado)).Should().BeFalse($"{anidado}: EP-3, abierto fuera del plan");
    }

    // ───────────── la matriz de D3 (§ 3, «Pruebas por capas») ─────────────

    /// <summary>Un Command representativo de cada clase y si D3 lo cierra.</summary>
    private static readonly (string Clase, string Comando, bool Cerrado)[] Clases =
    [
        ("cerrada: Visitas", "Visitas.Commands.CrearVisita.CrearVisitaCommand", true),
        ("cerrada: Asistente IA", "AsistenteIa.Edicion.EjecutarPlanTareaAsistenteCommand", true),
        ("cerrada: acreditación", "Documentos.Commands.MarcarAcreditacionSubida.MarcarAcreditacionSubidaCommand", true),
        ("cerrada: lista explícita", "Centros.Commands.CrearCentro.CrearCentroCommand", true),
        ("abierta EP-3", "Trabajadores.Commands.CrearTrabajador.CrearTrabajadorCommand", false),
        ("abierta D5", "Subcontratas.Commands.GuardarNotaInternaSubcontrata.GuardarNotaInternaSubcontrataCommand", false),
        ("baja DN-7", "Gestiones.Commands.EliminarGestion.EliminarGestionCommand", false),
        ("pendiente DN-5", "Comunicaciones.Commands.ActualizarDocumentoDesdeAdjunto.ActualizarDocumentoDesdeAdjuntoCommand", false),
        ("autoservicio", "Dashboard.Commands.GuardarPreferenciaDashboardCommand", false),
        ("Inbound", "Inbound.ContratosAcceso.Commands.CrearContratoAcceso.CrearContratoAccesoCommand", false),
    ];

    public static TheoryData<bool, EstadoLineaOutbound, PapelActivo, string> Matriz()
    {
        var datos = new TheoryData<bool, EstadoLineaOutbound, PapelActivo, string>();
        foreach (var marcado in new[] { true, false })
        {
            foreach (var estado in Enum.GetValues<EstadoLineaOutbound>())
            {
                foreach (var papel in new[] { PapelActivo.TenantDeOrigen, PapelActivo.Outbound, PapelActivo.SinPapel })
                {
                    foreach (var (clase, _, _) in Clases)
                        datos.Add(marcado, estado, papel, clase);
                }
            }
        }
        return datos;
    }

    [Theory]
    [MemberData(nameof(Matriz))]
    public async Task Matriz_marcador_por_linea_por_papel_por_clase(
        bool marcado, EstadoLineaOutbound estado, PapelActivo papel, string clase)
    {
        var (_, comando, cerrado) = Clases.Single(c => c.Clase == clase);
        var ejecucion = await EjecutarComponiendoAsync(comando, marcado, estado, papel);

        // D3 cierra solo al Tenant marcado sin línea Vigente, y solo lo cerrado; el papel no cambia nada (DN-6). El Tenant
        // sin marcador, con cualquier estado y sin filas P (SinLinea), pasa: regresión de los Tenants heredados (F-2).
        var debeCerrar = marcado && estado != EstadoLineaOutbound.Vigente && cerrado;
        var cerroD3 = ejecucion.Respuesta?.Error?.Codigo == ErroresLimiteTenantTec.OutboundCerrado.Codigo;
        cerroD3.Should().Be(debeCerrar, $"{clase}, marcado={marcado}, línea={estado}, papel={papel}");
        if (debeCerrar)
            ejecucion.LlegoAlHandler.Should().BeFalse();
        if (!cerrado)
            ejecucion.LecturasDelLimite.Should().Be(0, "lo que D3 no cierra no consulta el marcador ni la línea");
        if (!marcado)
            ejecucion.LecturasDeLaLinea.Should().Be(0, "sin marcador no se lee la línea");

        // Lo que no es Inbound ni lo cierra D3 llega al handler: la guarda por servicio no lo niega a un Tenant que no
        // es solo Inbound. Un Command de Inbound con papel Outbound o sin papel lo niega ella, con su propio código.
        var inboundFueraDeSuPapel = clase == "Inbound" && papel != PapelActivo.TenantDeOrigen;
        if (!debeCerrar && !inboundFueraDeSuPapel)
            ejecucion.LlegoAlHandler.Should().BeTrue($"{clase}, marcado={marcado}, línea={estado}, papel={papel}");
    }

    [Fact]
    public async Task Una_excepcion_al_leer_la_linea_se_propaga_en_un_Command_de_Outbound()
    {
        var limite = new OutboundCerradoTenantTecFijo(_ => throw new InvalidOperationException("lectura caída"));

        var accion = () => EjecutarSoloElLimite("Visitas.Commands.CrearVisita.CrearVisitaCommand", limite);

        await accion.Should().ThrowAsync<InvalidOperationException>("una lectura caída no abre la guarda");
    }

    [Fact]
    public async Task Sin_Tenant_activo_un_Command_de_Outbound_se_deniega()
    {
        var limite = OutboundCerradoTenantTecFijo.Abierto();
        var (respuesta, llego) = await EjecutarSoloElLimite("Incidencias.Commands.CrearIncidencia.CrearIncidenciaCommand",
            limite, sinTenantActivo: true);

        llego.Should().BeFalse("falla cerrado");
        respuesta!.Error!.Codigo.Should().Be(ErroresLimiteTenantTec.OutboundCerrado.Codigo);
    }

    // ───────────── composición ─────────────

    private sealed record Ejecucion(bool LlegoAlHandler, Result? Respuesta, int LecturasDelLimite, int LecturasDeLaLinea);

    private static Task<(Result? Respuesta, bool LlegoAlHandler)> EjecutarSoloElLimite(
        string relativo, IOutboundCerradoTenantTec limite, bool sinTenantActivo = false) =>
        Invocar<(Result?, bool)>(
            nameof(EjecutarSoloElLimiteTipado), relativo, sinTenantActivo ? null : (Guid?)Guid.NewGuid(), limite);

    private static async Task<(Result? Respuesta, bool LlegoAlHandler)> EjecutarSoloElLimiteTipado<TRequest, TResponse>(
        TRequest request, Guid? tenantActivo, IOutboundCerradoTenantTec limite) where TRequest : notnull
    {
        await using var servicios = new ServiceCollection().AddSingleton(limite).BuildServiceProvider();
        var llego = false;
        var respuesta = await new LimiteTenantTecBehavior<TRequest, TResponse>(new TenantActualFijo(tenantActivo), servicios)
            .Handle(request, _ => { llego = true; return Task.FromResult(default(TResponse)!); }, default);
        return (respuesta as Result, llego);
    }

    private static Task<Ejecucion> EjecutarComponiendoAsync(
        string relativo, bool marcado, EstadoLineaOutbound estado, PapelActivo papel) =>
        Invocar<Ejecucion>(nameof(EjecutarComponiendoTipadoAsync), relativo, marcado, estado, papel);

    /// <summary>
    /// Las dos guardas que deciden por el Producto Contratado, en su orden real (la guarda por servicio y, detrás, el límite de
    /// D3), con el servicio de verdad del límite sobre un Tenant activo que existe, con o sin marcador, y una línea fija.
    /// </summary>
    private static async Task<Ejecucion> EjecutarComponiendoTipadoAsync<TRequest, TResponse>(
        TRequest request, bool marcado, EstadoLineaOutbound estado, PapelActivo papel) where TRequest : notnull
    {
        var tenant = new Tenant("Tenant de prueba");
        if (marcado)
            tenant.MarcarComoParticipanteTec();
        var tenants = new TenantsQueryContextFalso();
        tenants.ListaTenants.Add(tenant);
        var linea = new EstadoLineaFijo(estado);
        var limite = new LimiteQueCuenta(new OutboundCerradoTenantTecService(tenants, linea));

        await using var servicios = new ServiceCollection()
            .AddSingleton<ITenantActual>(new TenantActualFijo(tenant.Id))
            .AddSingleton<ITenantSoloInbound>(new NoSoloInbound())
            .AddSingleton<IOutboundCerradoTenantTec>(limite)
            .BuildServiceProvider();

        var guarda = new GuardaPorServicioBehavior<TRequest, TResponse>(new UsuarioConPapel(papel), new CriterioDeOutbound(servicios));
        var limiteTec = new LimiteTenantTecBehavior<TRequest, TResponse>(new TenantActualFijo(tenant.Id), servicios);

        var llego = false;
        var resultado = await guarda.Handle(request,
            ct => limiteTec.Handle(request, _ => { llego = true; return Task.FromResult(default(TResponse)!); }, ct),
            default);
        return new Ejecucion(llego, resultado as Result, limite.Lecturas, linea.Preguntados.Count);
    }

    /// <summary>
    /// Invoca <paramref name="metodo"/> con el tipo del Command y el de su respuesta como argumentos genéricos: las guardas
    /// clasifican por <c>typeof(TRequest)</c>. El Command se crea sin su constructor; a las guardas solo les importa el tipo.
    /// </summary>
    private static Task<T> Invocar<T>(string metodo, string relativo, params object?[] resto)
    {
        var tipo = Tipo(relativo);
        var respuesta = tipo.GetInterfaces()
            .Single(i => i.IsGenericType && i.GetGenericTypeDefinition() == typeof(IRequest<>))
            .GetGenericArguments()[0];

        return (Task<T>)typeof(LimiteTenantTecTodoOutboundTests)
            .GetMethod(metodo, BindingFlags.NonPublic | BindingFlags.Static)!
            .MakeGenericMethod(tipo, respuesta)
            .Invoke(null, [RuntimeHelpers.GetUninitializedObject(tipo), .. resto])!;
    }

    private sealed class LimiteQueCuenta(IOutboundCerradoTenantTec real) : IOutboundCerradoTenantTec
    {
        public int Lecturas { get; private set; }

        public Task<bool> EstaCerradoAsync(Guid tenantBeneficiarioId, CancellationToken cancellationToken = default)
        {
            Lecturas++;
            return real.EstaCerradoAsync(tenantBeneficiarioId, cancellationToken);
        }
    }

    private sealed class EstadoLineaFijo(EstadoLineaOutbound estado) : IEstadoLineaOutbound
    {
        public List<Guid> Preguntados { get; } = [];

        public Task<EstadoLineaOutbound> ObtenerEstadoLineaOutboundAsync(Guid tenantId, CancellationToken cancellationToken = default)
        {
            Preguntados.Add(tenantId);
            return Task.FromResult(estado);
        }

        public async Task<bool> TieneLineaOutboundVigenteAsync(Guid tenantId, CancellationToken cancellationToken = default) =>
            await ObtenerEstadoLineaOutboundAsync(tenantId, cancellationToken) == EstadoLineaOutbound.Vigente;
    }

    private sealed class NoSoloInbound : ITenantSoloInbound
    {
        public Task<bool> EsSoloInboundAsync(Guid tenantId, CancellationToken cancellationToken = default) =>
            Task.FromResult(false);
    }

    private sealed class UsuarioConPapel(PapelActivo papel) : ICurrentUserService
    {
        public Task<Guid?> ObtenerUsuarioActualIdAsync() => Task.FromResult<Guid?>(Guid.NewGuid());
        public Task<string?> ObtenerRolEfectivoAsync() => Task.FromResult<string?>("Administrador");
        public Task<string?> ObtenerRolOrigenAsync() => Task.FromResult<string?>("Administrador");
        public Task<Guid?> ObtenerTenantOrigenIdAsync() => Task.FromResult<Guid?>(Guid.NewGuid());
        public Task<bool> TieneDobleFactorActivoAsync() => Task.FromResult(false);
        public Task<PapelActivo> ObtenerPapelActivoAsync() => Task.FromResult(papel);
    }
}
