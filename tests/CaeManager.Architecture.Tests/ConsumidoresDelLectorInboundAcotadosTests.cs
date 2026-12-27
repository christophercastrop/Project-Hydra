using CaeManager.Application.Inbound.ContratosAcceso.EvidenciasInbound;
using CaeManager.Application.Inbound.ContratosAcceso.Informes;
using CaeManager.Application.Inbound.ContratosAcceso.LecturaInbound;
using CaeManager.Application.Inbound.ContratosAcceso.Queries.ObtenerColaValidacionInbound;
using CaeManager.Application.Inbound.ContratosAcceso.Queries.ObtenerLecturaInbound;
using CaeManager.Architecture.Tests.Soporte;
using FluentAssertions;

namespace CaeManager.Architecture.Tests;

/// <summary>
/// <b>La lectura Inbound entre Tenants solo la consumen los handlers que deciden antes la cartera.</b>
///
/// <para>
/// Las funciones <c>app_inbound_*</c> que hay detrás de <see cref="ILectorDocumentosInbound"/> garantizan el Tenant lector
/// (del contexto firmado), el contrato de acceso y la autorización del Tenant de la Empresa contratista, pero no la cartera:
/// no saben qué Clientes empresariales tiene asignados el Gestor CAE. Esa mitad la pone
/// <see cref="LecturaInboundAutoridad"/> en los handlers de <c>ObtenerLecturaInboundQueries</c>, en
/// <c>ObtenerColaValidacionInboundQueryHandler</c>, en <c>RegistrarEvidenciaInboundCommandHandler</c> y en
/// <c>ValidarEvidenciaInboundCommandHandler</c> a través de <see cref="ISerializacionFechasDocumentoOriginal"/>. Un consumidor nuevo que
/// inyectara el lector directamente leería los Documentos de otro Tenant de cualquier contrato del Tenant lector, fuera de
/// la cartera del usuario, y ningún test de comportamiento lo vería: la base respondería igual.
/// </para>
///
/// <para>
/// No congela el número de consumidores para siempre: obliga a que añadir uno pase por esta lista y por su motivo.
/// </para>
/// </summary>
public class ConsumidoresDelLectorInboundAcotadosTests
{
    private static readonly Type AdaptadorFechas = typeof(CaeManager.Infrastructure.Inbound.Persistence.SerializacionFechasDocumentoOriginal);

    private static readonly Type[] ConsumidoresAutorizados =
    [
        typeof(ObtenerAutorizacionInboundQueryHandler),
        typeof(ObtenerDocumentosInboundQueryHandler),
        typeof(ObtenerArchivoInboundQueryHandler),
        // Inbound M1, PR 4: registrar la copia de evidencia validada lee la autorización, el Documento y su archivo. Decide
        // antes la autoridad con LecturaInboundAutoridad, como los tres de arriba.
        typeof(RegistrarEvidenciaInboundCommandHandler),
        // B-22: el veredicto previo lee la autorización, el Documento y su archivo (para su huella) tras decidir la autoridad
        // con LecturaInboundAutoridad, como el registro de la evidencia.
        typeof(RegistrarVeredictoInboundCommandHandler),
        typeof(DecidirRevalidacionInboundCommandHandler),
        // Cerrar a mano: mira en el listado si quien cierra subió la versión, tras decidir la autoridad con LecturaInboundAutoridad.
        typeof(CerrarVeredictoInboundCommandHandler),
        // Demo mínima (DECISION_LOG 2026-11-17, opción b): la cola de validación lista los Documentos autorizados de cada
        // contrato legible según LecturaInboundAutoridad.LegiblesAsync (la regla de PuedeLeerAsync en la consulta), igual
        // que ObtenerDocumentosInboundQueryHandler.
        typeof(ObtenerColaValidacionInboundQueryHandler),
        typeof(ObtenerDecisionesRevalidacionQueryHandler),
        typeof(ObtenerPreviaEdicionGeneralQueryHandler),
        typeof(AplicarEdicionGeneralCommandHandler),
        // Demo Inbound P6: el archivo pedido desde la cola de validación. Pide ValidarInbound y LeerInbound y luego abre con
        // la misma apertura que ObtenerArchivoInboundQueryHandler, que decide la cartera con LecturaInboundAutoridad.
        typeof(ObtenerArchivoParaValidarInboundQueryHandler),
    ];

    /// <summary>
    /// <see cref="IAlmacenOriginalesInbound"/> abre binarios de la carpeta del Tenant de la Empresa contratista con su clave:
    /// cruza a propósito el aislamiento del almacenamiento por Tenant, así que solo lo usan quienes ya pasaron la autoridad
    /// y obtuvieron la referencia de <c>app_inbound_archivo_autorizado</c>. <see cref="OriginalesInbound"/> es el auxiliar
    /// que lo lee entero y no decide nada.
    /// </summary>
    private static readonly Type[] ConsumidoresAutorizadosDelAlmacenDeOriginales =
    [
        typeof(ObtenerArchivoInboundQueryHandler),
        typeof(ObtenerArchivoParaValidarInboundQueryHandler),
        typeof(RegistrarEvidenciaInboundCommandHandler),
        typeof(RegistrarVeredictoInboundCommandHandler),
        typeof(DecidirRevalidacionInboundCommandHandler),
        typeof(OriginalesInbound),
    ];

    // Infrastructure también: un servicio de fondo o un adaptador que inyectara el lector o el almacén de originales leería
    // otro Tenant sin la cartera, igual que uno de Application o Web. Sus implementaciones no cuentan como consumidoras
    // (implementar no es inyectar) y el registro de dependencias solo resuelve, no inyecta.
    private static readonly string[] EnsambladosEscaneados = ["CaeManager.Application", "CaeManager.Web", "CaeManager.Infrastructure"];

    [Fact]
    public void Solo_los_handlers_que_deciden_la_cartera_dependen_del_lector_Inbound()
    {
        var consumidores = EnsambladosEscaneados
            .Select(ReflexionArquitecturaHelper.CargarAssembly)
            .SelectMany(a => ReflexionArquitecturaHelper.TiposQueReferencianTipo(a, typeof(ILectorDocumentosInbound)))
            .Select(Exterior)
            .Distinct()
            .ToList();

        consumidores.Should().BeEquivalentTo([.. ConsumidoresAutorizados, AdaptadorFechas],
            "las funciones app_inbound_* garantizan el Tenant, el contrato y la autorización, pero no la cartera; solo estos " +
            "handlers y su adaptador de veredictos comprueban LecturaInboundAutoridad, y otro consumidor leería Documentos de otro Tenant " +
            "fuera de la cartera del usuario");
    }

    [Fact]
    public void Los_handlers_autorizados_dependen_del_lector_y_de_la_cartera()
    {
        // Control: el escaneo de arriba ve a todos los de la lista; si dejaran de inyectar el lector, la lista se quedaría muerta.
        foreach (var handler in ConsumidoresAutorizados)
        {
            var parametros = handler.GetConstructors().Single().GetParameters().Select(p => p.ParameterType).ToList();
            parametros.Should().Contain(typeof(ILectorDocumentosInbound), handler.Name);
            parametros.Should().Contain(typeof(CaeManager.Application.Common.IAlcanceDatosService),
                $"{handler.Name}: la cartera la decide quien llama al lector");
        }
    }

    [Fact]
    public void Solo_los_consumidores_del_lector_abren_originales_del_Tenant_de_la_Empresa_contratista()
    {
        var consumidores = EnsambladosEscaneados
            .Select(ReflexionArquitecturaHelper.CargarAssembly)
            .SelectMany(a => ReflexionArquitecturaHelper.TiposQueReferencianTipo(a, typeof(IAlmacenOriginalesInbound)))
            .Select(Exterior)
            .Where(t => t != typeof(IAlmacenOriginalesInbound))
            .Distinct()
            .ToList();

        consumidores.Should().BeEquivalentTo(ConsumidoresAutorizadosDelAlmacenDeOriginales,
            "abrir un original con la clave de otro Tenant solo es legítimo después de la autoridad de la lectura y con la " +
            "referencia que devuelve la base; otro consumidor podría leer binarios de cualquier Tenant");
        ConsumidoresAutorizadosDelAlmacenDeOriginales.Where(t => t != typeof(OriginalesInbound))
            .Should().OnlyContain(t => ConsumidoresAutorizados.Contains(t), "quien abre el original es quien decide antes la autoridad");
    }

    /// <summary>
    /// Los dos escaneos de arriba miran constructores, campos y propiedades: no ven un
    /// <c>GetRequiredService&lt;IAlmacenOriginalesInbound&gt;()</c>, un <c>typeof</c> ni un cast dentro del cuerpo de un
    /// método. Este lee también el IL de los cuerpos (<see cref="ReflexionArquitecturaHelper.TiposQueNombranTipoEnIl"/>),
    /// sin excluir la composición, así que la lista nombra además a quien implementa cada puerto y al registro que lo
    /// resuelve. Program.cs no aparece: no los pide.
    /// </summary>
    [Fact]
    public void Ningun_cuerpo_de_metodo_pide_el_lector_ni_el_almacen_de_originales_fuera_de_sus_consumidores()
    {
        NombranEnIl(typeof(IAlmacenOriginalesInbound)).Should().BeEquivalentTo(
            [
                .. ConsumidoresAutorizadosDelAlmacenDeOriginales,
                // La implementación (ADR-013 M2, K-3) y su registro.
                typeof(CaeManager.Infrastructure.Inbound.FileStorage.AdaptadorAlmacenOriginalesInbound),
                typeof(CaeManager.Infrastructure.DependencyInjection.InfrastructureServiceCollectionExtensions),
            ],
            "abrir un original de otro Tenant solo es legítimo después de la autoridad de la lectura; pedir el puerto dentro " +
            "de un método lo saltaría igual que inyectarlo");

        NombranEnIl(typeof(ILectorDocumentosInbound)).Should().BeEquivalentTo(
            [
                .. ConsumidoresAutorizados,
                AdaptadorFechas,
                typeof(CaeManager.Infrastructure.Inbound.Autorizacion.LectorDocumentosInboundEnBase),
                typeof(CaeManager.Infrastructure.DependencyInjection.InfrastructureServiceCollectionExtensions),
            ],
            "el lector entre Tenants sin la cartera solo lo piden los handlers que la deciden antes");
    }

    [Fact]
    public void Solo_los_handlers_de_veredicto_y_la_captura_ciega_piden_el_bloqueo_del_Documento_original()
    {
        Type[] handlers = [typeof(RegistrarEvidenciaInboundCommandHandler), typeof(ValidarEvidenciaInboundCommandHandler),
            typeof(RegistrarVeredictoInboundCommandHandler), typeof(DecidirRevalidacionInboundCommandHandler),
            typeof(AplicarEdicionGeneralCommandHandler), typeof(CapturaSombraInbound)];
        var registroDi = typeof(CaeManager.Infrastructure.DependencyInjection.InfrastructureServiceCollectionExtensions);
        NombranEnIl(typeof(ISerializacionFechasDocumentoOriginal)).Select(Exterior).Distinct().Should().BeEquivalentTo(
            [
                .. handlers,
                AdaptadorFechas,
                registroDi,
            ],
            "la relectura deja traza en el Tenant propietario y solo se pide después de decidir la cartera");

        NombranEnIl(AdaptadorFechas).Select(Exterior).Where(t => t != AdaptadorFechas).Distinct().Should().BeEquivalentTo([registroDi],
            "una dependencia del adaptador concreto también debe pasar por el puerto reservado a la validación");

        foreach (var handler in handlers)
            handler.GetConstructors().Single().GetParameters().Select(p => p.ParameterType)
                .Should().Contain(typeof(CaeManager.Application.Common.IAlcanceDatosService));
    }

    /// <summary>
    /// La lectura inversa X-2 (<c>app_inbound_tec_requerimientos()</c>) da al Tenant TEC requisitos de otros Tenants. Solo la
    /// pide <see cref="CaeManager.Application.Inbound.AutorizacionesLectura.Queries.ObtenerRequerimientosTec.ObtenerRequerimientosTecQueryHandler"/>,
    /// que decide antes la capacidad ParticipanteTec y el alcance de datos y solo enseña sujetos asignados (D8), y la subida
    /// a un requerimiento (demo P2), que pide la misma capacidad antes de leer y revalida el sujeto contra esa Query.
    /// </summary>
    [Fact]
    public void Solo_ObtenerRequerimientosTec_y_la_subida_piden_la_lectura_inversa_X2()
    {
        NombranEnIl(typeof(CaeManager.Application.Inbound.AutorizacionesLectura.Queries.ObtenerRequerimientosTec.ILectorRequerimientosTec))
            .Select(Exterior).Distinct().Should().BeEquivalentTo(
            [
                typeof(CaeManager.Application.Inbound.AutorizacionesLectura.Queries.ObtenerRequerimientosTec.ObtenerRequerimientosTecQueryHandler),
                typeof(CaeManager.Application.Inbound.AutorizacionesLectura.Commands.SubirDocumentoRequerimientoTec.SubirDocumentoRequerimientoTecCommandHandler),
                typeof(CaeManager.Infrastructure.Inbound.Autorizacion.LectorRequerimientosTecEnBase),
                typeof(CaeManager.Infrastructure.DependencyInjection.InfrastructureServiceCollectionExtensions),
            ],
            "otro consumidor leería los requisitos de los Tenants TCE sin la capacidad ni el filtro de sujetos asignados");
    }

    /// <summary>
    /// El cotejo de CIF (B-07, <c>app_inbound_empresa_por_cif</c>) da al Tenant TCE la razón social de un Tenant TEC. La función
    /// solo comprueba el contexto firmado y la línea Inbound; la capacidad del alta de la Empresa contratista
    /// (<c>GestionarInbound</c>) la comprueba el único handler que lo pide. Otro consumidor podría cotejar con una capacidad
    /// menor (por ejemplo, la de solo lectura).
    /// </summary>
    [Fact]
    public void Solo_el_handler_del_cotejo_pide_el_cotejo_de_CIF()
    {
        NombranEnIl(typeof(CaeManager.Application.Inbound.ContratosAcceso.Queries.CotejarCifEmpresaContratista.ICotejoCifInbound))
            .Select(Exterior).Distinct().Should().BeEquivalentTo(
            [
                typeof(CaeManager.Application.Inbound.ContratosAcceso.Queries.CotejarCifEmpresaContratista.CotejarCifEmpresaContratistaQueryHandler),
                typeof(CaeManager.Infrastructure.Inbound.Autorizacion.CotejoCifInboundEnBase),
                typeof(CaeManager.Infrastructure.DependencyInjection.InfrastructureServiceCollectionExtensions),
            ],
            "otro consumidor cotejaría CIF sin la capacidad del alta de la Empresa contratista");
    }

    /// <summary>
    /// El vínculo por CIF (DN-1 (b), <c>app_inbound_vincular_contrato_por_cif</c>) escribe el Tenant TEC de un contrato. La
    /// función comprueba el Tenant del contexto y la línea Inbound; la capacidad <c>GestionarInbound</c>, el lado de gestión y la
    /// cartera del Cliente empresarial los comprueba el único handler que la pide. Otro consumidor vincularía contratos fuera de cartera.
    /// </summary>
    [Fact]
    public void Solo_el_handler_del_vinculo_pide_el_vinculo_por_CIF()
    {
        NombranEnIl(typeof(CaeManager.Application.Inbound.ContratosAcceso.Commands.VincularTenantContratista.IVinculoContratoPorCif))
            .Select(Exterior).Distinct().Should().BeEquivalentTo(
            [
                typeof(CaeManager.Application.Inbound.ContratosAcceso.Commands.VincularTenantContratista.VincularTenantContratistaCommandHandler),
                typeof(CaeManager.Infrastructure.Inbound.Autorizacion.VinculoContratoPorCifEnBase),
                typeof(CaeManager.Infrastructure.DependencyInjection.InfrastructureServiceCollectionExtensions),
            ],
            "otro consumidor vincularía contratos sin la capacidad ni la cartera del Gestor CAE");
    }

    /// <summary>
    /// La decisión del Tenant TCE sobre una asignación (<c>app_inbound_tce_decidir_asignacion</c>, asignaciones confirmables,
    /// PR 2) escribe en una fila del Tenant TEC. La función comprueba el Tenant del contexto, la línea Inbound y que la
    /// asignación sea del contrato nombrado; la capacidad <c>GestionarInbound</c>, el lado de gestión, la impersonación y la
    /// cartera del contrato los comprueba el único handler que la pide. Otro consumidor decidiría fuera de cartera o sin auditoría.
    /// </summary>
    [Fact]
    public void Solo_el_handler_de_la_decision_pide_la_decision_sobre_una_asignacion()
    {
        NombranEnIl(typeof(CaeManager.Application.Inbound.ContratosAcceso.Commands.DecidirAsignacionTrabajador.IDecisorAsignacionTrabajadorTce))
            .Select(Exterior).Distinct().Should().BeEquivalentTo(
            [
                typeof(CaeManager.Application.Inbound.ContratosAcceso.Commands.DecidirAsignacionTrabajador.DecidirAsignacionTrabajadorCommandHandler),
                typeof(CaeManager.Infrastructure.Inbound.Autorizacion.DecisorAsignacionTrabajadorTceEnBase),
                typeof(CaeManager.Infrastructure.DependencyInjection.InfrastructureServiceCollectionExtensions),
            ],
            "otro consumidor decidiría asignaciones sin la capacidad, la cartera ni la auditoría del Tenant TCE");
    }

    /// <summary>
    /// El predicado del atajo (<c>app_inbound_tenant_tec_elegible_para_contrato</c>) dice si el Tenant TEC de un contrato del
    /// Tenant del contexto sigue siendo elegible: un bit sobre el estado de otro Tenant. La capacidad, el lado de gestión y la
    /// cartera los comprueba el único handler que lo pide, antes de llamar.
    /// </summary>
    [Fact]
    public void Solo_el_handler_del_atajo_pide_la_elegibilidad_del_Tenant_TEC_de_referencia()
    {
        NombranEnIl(typeof(CaeManager.Application.Inbound.ContratosAcceso.Commands.VincularTenantContratista.ITenantTecDeReferenciaElegible))
            .Select(Exterior).Distinct().Should().BeEquivalentTo(
            [
                typeof(CaeManager.Application.Inbound.ContratosAcceso.Commands.VincularTenantContratista.VincularComoEnContratoCommandHandler),
                typeof(CaeManager.Infrastructure.Inbound.Autorizacion.TenantTecDeReferenciaElegibleEnBase),
                typeof(CaeManager.Infrastructure.DependencyInjection.InfrastructureServiceCollectionExtensions),
            ],
            "otro consumidor preguntaría por el estado del Tenant TEC de un contrato sin la capacidad ni la cartera del Gestor CAE");
    }

    /// <summary>
    /// La señal X-3 (B-12, <c>app_inbound_senalar</c>) escribe en Tenants TCE. Hoy la emiten la subida a un requerimiento,
    /// después de crear o renovar el Documento (<c>DocumentoSubido</c>), su recuperación por evento (#184)
    /// y la declaración del perfil del Trabajador, después
    /// de guardarlo (<c>PerfilTrabajadorCambiado</c>, IN-43b; es el único punto que escribe el perfil, y la purga por
    /// anonimización lo borra sin señal porque la lectura y la señal excluyen al anonimizado). Un emisor nuevo es un punto de
    /// entrada que el inventario de B-12 tiene que recoger (con su test) antes de entrar aquí.
    /// </summary>
    [Fact]
    public void Solo_la_subida_a_un_requerimiento_y_la_declaracion_del_perfil_emiten_la_senal_Inbound()
    {
        NombranEnIl(typeof(CaeManager.Application.Inbound.Senales.ISenalizadorInbound))
            .Select(Exterior).Distinct().Should().BeEquivalentTo(
            [
                typeof(CaeManager.Application.Inbound.AutorizacionesLectura.Commands.SubirDocumentoRequerimientoTec.SubirDocumentoRequerimientoTecCommandHandler),
                // IN-43b: la señal del perfil, con su fila en el inventario de B-12 y DeclararPerfilTrabajadorCommandTests.
                typeof(CaeManager.Application.Inbound.PerfilesTrabajador.Commands.DeclararPerfilTrabajador.DeclararPerfilTrabajadorCommandHandler),
                typeof(CaeManager.Infrastructure.Inbound.Senales.SenalizadorInboundEnBase),
                // #184: recupera la señal de una subida ya confirmada, solo por evento del Tenant TEC y con X-1 vigente.
                typeof(CaeManager.Infrastructure.Inbound.Senales.SuscriptorSenalesInbound),
                typeof(CaeManager.Infrastructure.DependencyInjection.InfrastructureServiceCollectionExtensions),
            ],
            "un emisor nuevo de la señal entre Tenants entra con su fila en el inventario de B-12 y su test");
    }

    /// <summary>
    /// La lectura del perfil del Trabajador (IN-43b, <c>app_inbound_perfiles_del_contrato</c>) garantiza el Tenant, el contrato
    /// y la condición de X-1, pero no la cartera, igual que <see cref="ILectorDocumentosInbound"/>. Hasta que el cálculo de
    /// requisitos la consuma (PR 2b), nadie la pide: el primer consumidor entra aquí con su motivo y decide antes la cartera.
    /// </summary>
    [Fact]
    public void Nadie_pide_todavia_la_lectura_del_perfil_del_Trabajador()
    {
        NombranEnIl(typeof(ILectorPerfilesInbound)).Select(Exterior).Distinct().Should().BeEquivalentTo(
            [
                typeof(CaeManager.Infrastructure.Inbound.Autorizacion.LectorPerfilesInboundEnBase),
                typeof(CaeManager.Infrastructure.DependencyInjection.InfrastructureServiceCollectionExtensions),
            ],
            "otro consumidor leería el perfil de los Trabajadores de otro Tenant fuera de la cartera del usuario");
    }

    /// <summary>
    /// La lectura de las asignaciones de un contrato (<c>app_inbound_tce_asignaciones_del_contrato</c>) da al Tenant TCE nombre,
    /// apellidos y, si está Confirmada, el DNI de Trabajadores del Tenant TEC. La función comprueba el Tenant del contexto y el
    /// gate C1 a C3; la capacidad <c>GestionarInbound</c>, el lado de gestión y la cartera los comprueba el único handler que la
    /// pide. Otro consumidor leería esos datos con una capacidad menor o fuera de cartera.
    /// </summary>
    [Fact]
    public void Solo_el_handler_de_las_asignaciones_del_contrato_pide_su_lectura()
    {
        NombranEnIl(typeof(CaeManager.Application.Inbound.ContratosAcceso.Queries.ObtenerAsignacionesContratoAcceso.ILectorAsignacionesContratoTce))
            .Select(Exterior).Distinct().Should().BeEquivalentTo(
            [
                typeof(CaeManager.Application.Inbound.ContratosAcceso.Queries.ObtenerAsignacionesContratoAcceso.ObtenerAsignacionesContratoAccesoQueryHandler),
                typeof(CaeManager.Infrastructure.Inbound.Autorizacion.LectorAsignacionesContratoTceEnBase),
                typeof(CaeManager.Infrastructure.DependencyInjection.InfrastructureServiceCollectionExtensions),
            ],
            "otro consumidor leería Trabajadores del Tenant TEC sin la capacidad ni la cartera del Gestor CAE");

        var adaptador = typeof(CaeManager.Infrastructure.Inbound.Autorizacion.LectorAsignacionesContratoTceEnBase);
        NombranEnIl(adaptador).Select(Exterior).Where(t => t != adaptador).Distinct().Should().BeEquivalentTo(
            [typeof(CaeManager.Infrastructure.DependencyInjection.InfrastructureServiceCollectionExtensions)],
            "construir el adaptador concreto esquivaría el puerto reservado al handler");
    }

    /// <summary>
    /// La escritura de Trabajadores del Tenant TEC por el Tenant TCE. La base comprueba el contrato, la autorización de lectura
    /// y la relación con el Trabajador; la capacidad <c>GestionarInbound</c>, el interruptor, el lado de gestión, la
    /// impersonación y el ámbito de cada contrato los comprueba <c>AutoridadEscrituraTrabajadorContratista</c>, de la que
    /// derivan los dos handlers. Otro consumidor escribiría fuera de cartera o con la escritura apagada.
    /// </summary>
    [Fact]
    public void Solo_el_alta_y_la_correccion_piden_la_escritura_de_Trabajadores_del_Tenant_TEC()
    {
        NombranEnIl(typeof(CaeManager.Application.Inbound.TrabajadoresContratistas.Commands.IEscritorTrabajadoresContratistas))
            .Select(Exterior).Distinct().Should().BeEquivalentTo(
            [
                typeof(CaeManager.Application.Inbound.TrabajadoresContratistas.Commands.AutoridadEscrituraTrabajadorContratista),
                typeof(CaeManager.Application.Inbound.TrabajadoresContratistas.Commands.DarDeAltaTrabajadorContratistaCommandHandler),
                typeof(CaeManager.Application.Inbound.TrabajadoresContratistas.Commands.CorregirTrabajadorContratistaCommandHandler),
                typeof(CaeManager.Infrastructure.Inbound.Autorizacion.EscritorTrabajadoresContratistasEnBase),
                typeof(CaeManager.Infrastructure.DependencyInjection.InfrastructureServiceCollectionExtensions),
            ],
            "otro consumidor escribiría Trabajadores del Tenant TEC sin la capacidad, el interruptor ni la cartera");
        ConstruyeSoloElRegistro(typeof(CaeManager.Infrastructure.Inbound.Autorizacion.EscritorTrabajadoresContratistasEnBase));
    }

    /// <summary>
    /// La lectura ampliada da el DNI de los Trabajadores por confirmar (Chris, 2026-12-24, R2) y solo con el interruptor
    /// encendido: la capacidad, el lado de gestión, la cartera, el Centro y el interruptor los comprueba el único handler que la
    /// pide.
    /// </summary>
    [Fact]
    public void Solo_el_listado_de_Trabajadores_pide_la_lectura_que_da_el_DNI_de_los_pendientes()
    {
        NombranEnIl(typeof(CaeManager.Application.Inbound.TrabajadoresContratistas.Queries.ObtenerTrabajadoresContratistas.ILectorTrabajadoresContratistas))
            .Select(Exterior).Distinct().Should().BeEquivalentTo(
            [
                typeof(CaeManager.Application.Inbound.TrabajadoresContratistas.Queries.ObtenerTrabajadoresContratistas.ObtenerTrabajadoresContratistasQueryHandler),
                typeof(CaeManager.Infrastructure.Inbound.Autorizacion.LectorTrabajadoresContratistasEnBase),
                typeof(CaeManager.Infrastructure.DependencyInjection.InfrastructureServiceCollectionExtensions),
            ],
            "otro consumidor leería el DNI de Trabajadores por confirmar sin la cartera o con la escritura apagada");
        ConstruyeSoloElRegistro(typeof(CaeManager.Infrastructure.Inbound.Autorizacion.LectorTrabajadoresContratistasEnBase));
    }

    private static void ConstruyeSoloElRegistro(Type adaptador) =>
        NombranEnIl(adaptador).Select(Exterior).Where(t => t != adaptador).Distinct().Should().BeEquivalentTo(
            [typeof(CaeManager.Infrastructure.DependencyInjection.InfrastructureServiceCollectionExtensions)],
            "construir el adaptador concreto esquivaría el puerto reservado");

    /// <summary>P-4: nada de lo que lee el Tenant TEC lleva la identidad de un Gestor CAE ni de ningún usuario.</summary>
    [Fact]
    public void Los_DTO_de_la_lectura_inversa_no_llevan_identidad_de_persona_del_Tenant_TCE()
    {
        Type[] dtos =
        [
            typeof(CaeManager.Application.Inbound.AutorizacionesLectura.Queries.ObtenerRequerimientosTec.RequisitoTecDto),
            typeof(CaeManager.Application.Inbound.AutorizacionesLectura.Queries.ObtenerRequerimientosTec.RequerimientoTecDto),
        ];

        dtos.SelectMany(t => t.GetProperties()).Select(p => p.Name)
            .Should().HaveCountGreaterThan(20, "control positivo: la reflexión ve las propiedades")
            .And.NotContain(n => n.Contains("Gestor") || n.Contains("Usuario") || n.Contains("Email") || n.Contains("Correo")
                                 || n.Contains("Ejecutivo") || n.Contains("Subido"));
    }

    [Fact]
    public void Control_el_escaneo_de_cuerpos_ve_un_puerto_pedido_dentro_de_un_metodo()
    {
        Type[] sinteticos =
        [
            typeof(ConsumidorSinteticoDeOriginalesInbound),
            typeof(ConsumidorSinteticoDeOriginalesInboundEnLambda),
            typeof(ConsumidorSinteticoDeOriginalesInboundAsincrono),
        ];
        var ensamblado = typeof(ConsumidorSinteticoDeOriginalesInbound).Assembly;

        ReflexionArquitecturaHelper.TiposQueNombranTipoEnIl(ensamblado, typeof(IAlmacenOriginalesInbound))
            .Should().Contain(sinteticos, "si dejara de ver un cuerpo, una lambda o un método async, el test de arriba pasaría por ceguera");
        ReflexionArquitecturaHelper.TiposQueReferencianTipo(ensamblado, typeof(IAlmacenOriginalesInbound)).Select(Exterior)
            .Should().NotContain(sinteticos, "es la vía que el escaneo de firmas no ve: por eso existe el de cuerpos");
        // Y en la lambda y el async, la petición no está en el tipo exterior sino en uno anidado que genera el compilador.
        sinteticos.Skip(1).Should().OnlyContain(t => !ReferenciasIlNombra(t, typeof(IAlmacenOriginalesInbound)),
            "si el exterior ya la nombrara, el control no probaría que se recorren los tipos anidados");
    }

    private static bool ReferenciasIlNombra(Type tipo, Type nombrado) => ReferenciasIl.De(tipo).Contains(nombrado);

    private static List<Type> NombranEnIl(Type puerto) => EnsambladosEscaneados
        .Select(ReflexionArquitecturaHelper.CargarAssembly)
        .SelectMany(a => ReflexionArquitecturaHelper.TiposQueNombranTipoEnIl(a, puerto))
        .Distinct()
        .ToList();

    // Los tipos que genera el compilador (máquinas de estado, clausuras) se cuentan como su tipo exterior.
    private static Type Exterior(Type tipo)
    {
        while (tipo.DeclaringType is not null)
            tipo = tipo.DeclaringType;
        return tipo;
    }
}
