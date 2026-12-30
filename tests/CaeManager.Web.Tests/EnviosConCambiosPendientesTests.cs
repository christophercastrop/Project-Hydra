using System.Reflection;
using CaeManager.Application.Common;
using CaeManager.Application.Comunicaciones.Commands.AprobarRecordatorioConversacion;
using CaeManager.Application.Comunicaciones.Commands.CrearNotaInternaConversacion;
using CaeManager.Application.Comunicaciones.Commands.MigrarConversacionACorreo;
using CaeManager.Application.Comunicaciones.Commands.ResponderConversacion;
using CaeManager.Application.Comunicaciones.Commands.ResponderConversacionWhatsApp;
using CaeManager.Application.Integraciones;
using CaeManager.Application.Integraciones.Queries.ComprobarAccesoBuzon;
using CaeManager.Application.Integraciones.Queries.ObtenerEstructuraBuzon;
using CaeManager.Application.Integraciones.Queries.ObtenerMensajesCarpeta;
using CaeManager.Domain.Common;
using CaeManager.Domain.Comunicaciones;
using CaeManager.Domain.Integraciones;
using CaeManager.Infrastructure.MultiTenancy;
using CaeManager.Infrastructure.Persistence;
using FluentAssertions;
using MediatR;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Xunit;
using Doble = CaeManager.Web.Tests.LecturasTrasUnCambioDeOtroCircuitoTests.Doble;

namespace CaeManager.Web.Tests;

/// <summary>
/// Enviar un mensaje no guarda lo que el circuito tuviera pendiente en otra cosa: se rechaza antes de llamar al proveedor. La
/// credencial del buzón se lee como está guardada y, si el envío la renueva al pedir el token, la guarda antes de salir, así que
/// un mensaje que el proveedor ya aceptó se registra. Una consulta del buzón que la renueva tampoco deja nada pendiente que bloquee lo
/// que venga después en el mismo circuito, termine como termine. Por MediatR y con el <see cref="CaeManagerDbContext"/> real; solo el proveedor es un doble.
/// </summary>
public partial class EnviosConCambiosPendientesTests : HiloReasignadoEnOtroCircuito
{
    private const string Correo = "Responder por correo";
    private const string CorreoDeVega = "Responder por correo con un texto de Vega";
    private const string WhatsApp = "Responder por WhatsApp";
    private const string Migracion = "Migrar a correo";
    private const string Recordatorio = "Aprobar el recordatorio";
    private const string Texto = "Buenos días: revisamos la documentación recibida y os contestamos esta misma semana.";
    private const string RefrescoInicial = "refresco-inicial";
    private const string RefrescoDeOtroCircuito = "de-otro-circuito";

    private const string Carpetas = "Carpetas del buzón";
    private const string MensajesDeCarpeta = "Mensajes de una carpeta";
    private const string ComprobarAcceso = "Comprobar acceso";

    private const string Termina = "termina";
    private const string SeCancela = "se cancela";
    private const string SeCancelaAlRenovar = "se cancela al renovar";
    private const string GraphLanza = "Graph lanza";
    private const string GraphFalla = "Graph responde con un fallo";

    private readonly IMicrosoft365GraphClient _graph = DispatchProxy.Create<IMicrosoft365GraphClient, Proveedor>();
    private readonly IWhatsAppCloudApiClient _meta = DispatchProxy.Create<IWhatsAppCloudApiClient, Proveedor>();
    private Guid _hiloId;
    private Guid _otroHiloId;
    private Guid _buzonId;
    private Guid _otroBuzonId;
    private Guid _propuestaId;
    private Guid _respuestaDeVegaId;

    /// <summary>
    /// <see cref="Correo"/> y <see cref="Recordatorio"/> salen con la respuesta directa de Graph; <see cref="CorreoDeVega"/> y
    /// <see cref="Migracion"/>, con un borrador que se envía después y vuelve a pasar la puerta.
    /// </summary>
    public static TheoryData<string> Vias => new([Correo, CorreoDeVega, WhatsApp, Migracion, Recordatorio]);

    public static TheoryData<string> ViasDeCorreo => new([Correo, CorreoDeVega, Migracion, Recordatorio]);

    public static TheoryData<string, string> ConsultasQueNoTerminan => Combinar(SeCancela, SeCancelaAlRenovar, GraphLanza, GraphFalla);

    public static TheoryData<string, string> ConsultasYFinales => Combinar(Termina, SeCancela, SeCancelaAlRenovar, GraphLanza, GraphFalla);

    [Fact]
    public async Task La_reserva_sigue_vigente_al_registrar_la_salida_y_ya_consta_aprobada_cuando_Graph_acepta()
    {
        await using var circuito = await AbrirAsync(Recordatorio);
        var proveedor = ProveedorDe(Recordatorio);
        EstadoPropuestaRecordatorio? alRegistrar = null;
        EstadoPropuestaRecordatorio? alAceptar = null;
        proveedor.AlAceptar = async () =>
        {
            await using var lectura = CrearContexto(_tenant);
            alAceptar = (await lectura.PropuestasRecordatorioConversacion.SingleAsync()).Estado;
        };

        var resultado = await EnviarAsync(Recordatorio, circuito, () =>
        {
            using var lectura = CrearContexto(_tenant);
            alRegistrar = lectura.PropuestasRecordatorioConversacion.Single().Estado;
        });

        resultado.EsExitoso.Should().BeTrue();
        alRegistrar.Should().Be(EstadoPropuestaRecordatorio.Reservada);
        alAceptar.Should().Be(EstadoPropuestaRecordatorio.Aprobada);
        proveedor.Aceptados.Should().Be(1);
    }

    [Fact]
    public async Task Si_otra_aprobacion_recupera_la_reserva_el_envio_anterior_no_sale_ni_la_libera()
    {
        await using var circuito = await AbrirAsync(Recordatorio);
        var proveedor = ProveedorDe(Recordatorio);
        Guid? versionNueva = null;
        proveedor.AlRenovar = async () =>
        {
            await using var otro = CrearContexto(_tenant);
            var propuesta = await otro.PropuestasRecordatorioConversacion.SingleAsync();
            propuesta.Estado.Should().Be(EstadoPropuestaRecordatorio.Reservada);
            propuesta.LiberarTrasEnvioFallido();
            await otro.SaveChangesAsync();
            propuesta.ReservarParaGraph(DateTime.UtcNow).EsExitoso.Should().BeTrue();
            await otro.SaveChangesAsync();
            versionNueva = propuesta.Version;
        };

        var resultado = await EnviarAsync(Recordatorio, circuito);

        resultado.EsFallido.Should().BeTrue();
        proveedor.Aceptados.Should().Be(0);
        versionNueva.Should().NotBeNull();
        await using var lectura = CrearContexto(_tenant);
        var vigente = await lectura.PropuestasRecordatorioConversacion.SingleAsync();
        vigente.Version.Should().Be(versionNueva!.Value);
        vigente.Estado.Should().Be(EstadoPropuestaRecordatorio.Reservada);
    }

    /// <summary>El token del buzón está caducado en todas las pruebas: cada envío por correo renueva la credencial antes de salir.</summary>
    [Theory]
    [MemberData(nameof(Vias))]
    public async Task Sin_nada_ajeno_pendiente_el_mensaje_sale_y_se_registra_con_la_credencial_renovada(string via)
    {
        await using var circuito = await AbrirAsync(via);

        (await EnviarAsync(via, circuito)).EsExitoso.Should().BeTrue();

        ProveedorDe(via).Aceptados.Should().Be(1);
        await using var lectura = CrearContexto(_tenant);
        (await SalientesAsync(lectura)).Should().Be(1);
        (await lectura.CredencialesIntegracion.SingleAsync(c => c.ConexionIntegracionId == _buzonId)).RefreshToken
            .Should().Be(via == WhatsApp ? RefrescoInicial : Proveedor.RefrescoNuevo);
        if (via == Recordatorio)
            (await lectura.PropuestasRecordatorioConversacion.SingleAsync()).Estado.Should().Be(EstadoPropuestaRecordatorio.Aprobada);
    }

    [Theory]
    [MemberData(nameof(Vias))]
    public async Task Con_cambios_sin_guardar_en_otra_conversacion_no_sale_ni_los_guarda_ni_los_pierde(string via)
    {
        await using var circuito = await AbrirAsync(via);
        var ajena = circuito.Conversaciones.Local.Single(c => c.Id == _otroHiloId);
        var ejecutivo = Guid.NewGuid();
        ajena.Asignar(ejecutivo);

        var resultado = await EnviarAsync(via, circuito);

        await NadaHaSalidoAsync(via, resultado);
        ajena.EjecutivoAsignadoId.Should().Be(ejecutivo);
        circuito.Entry(ajena).State.Should().Be(EntityState.Modified);
    }

    /// <summary>Lo ajeno aparece con la puerta ya abierta y la salida registrada: lo ve la comprobación pegada al envío.</summary>
    [Theory]
    [MemberData(nameof(Vias))]
    public async Task Con_un_cambio_ajeno_que_aparece_antes_de_llamar_al_proveedor_tampoco_sale(string via)
    {
        await using var circuito = await AbrirAsync(via);

        var resultado = await EnviarAsync(via, circuito,
            () => circuito.Conversaciones.Local.Single(c => c.Id == _otroHiloId).Asignar(Guid.NewGuid()));

        await NadaHaSalidoAsync(via, resultado);
    }

    [Fact]
    public async Task La_credencial_pendiente_de_otra_conexion_si_es_un_cambio_ajeno()
    {
        await using var circuito = await AbrirAsync(Correo);
        var otra = await circuito.CredencialesIntegracion.SingleAsync(c => c.ConexionIntegracionId == _otroBuzonId);

        var resultado = await EnviarAsync(Correo, circuito, () => otra.ActualizarRefreshToken("de-otra-operacion"));

        await NadaHaSalidoAsync(Correo, resultado);
        await using var lectura = CrearContexto(_tenant);
        (await lectura.CredencialesIntegracion.SingleAsync(c => c.ConexionIntegracionId == _otroBuzonId)).RefreshToken.Should().Be(RefrescoInicial);
    }

    /// <summary>
    /// La misma credencial por la que sale el mensaje, pero sin renovar: el token seguía vigente y lo que aparece es otro
    /// refresh token. No es la renovación que hace el envío, así que cuenta como cambio ajeno.
    /// </summary>
    [Fact]
    public async Task Un_cambio_de_la_credencial_del_envio_que_no_es_su_renovacion_tambien_es_ajeno()
    {
        await using var circuito = await AbrirAsync(Correo);
        var credencial = await circuito.CredencialesIntegracion.SingleAsync(c => c.ConexionIntegracionId == _buzonId);
        credencial.ActualizarAccessTokenCacheado("token-vigente", DateTime.UtcNow.AddHours(1));
        await circuito.SaveChangesAsync();

        var resultado = await EnviarAsync(Correo, circuito, () => credencial.ActualizarRefreshToken("de-otra-operacion"));

        await NadaHaSalidoAsync(Correo, resultado);
        ProveedorDe(Correo).Renovaciones.Should().Be(0, "control del instrumento: el token seguía vigente");
        (await RefrescoGuardadoAsync()).Should().Be(RefrescoInicial);
    }

    /// <summary>Lo ajeno aparece mientras Graph crea el borrador: lo ve la puerta que el cliente de Graph pasa antes de enviarlo.</summary>
    [Theory]
    [InlineData(CorreoDeVega)]
    [InlineData(Migracion)]
    public async Task Con_un_cambio_ajeno_que_aparece_al_crear_el_borrador_no_se_envia(string via)
    {
        await using var circuito = await AbrirAsync(via);
        ProveedorDe(via).AlCrearElBorrador = () => circuito.Conversaciones.Local.Single(c => c.Id == _otroHiloId).Asignar(Guid.NewGuid());

        var resultado = await EnviarAsync(via, circuito);

        await NadaHaSalidoAsync(via, resultado);
        ProveedorDe(via).Borradores.Should().Be(1, "control del instrumento: la primera comprobación lo dejó pasar");
    }

    [Theory]
    [InlineData(Correo, 0)]
    [InlineData(Recordatorio, 0)]
    [InlineData(CorreoDeVega, 1)]
    [InlineData(Migracion, 1)]
    public async Task Control_solo_el_borrador_vuelve_a_pasar_la_puerta(string via, int borradores)
    {
        await using var circuito = await AbrirAsync(via);

        (await EnviarAsync(via, circuito)).EsExitoso.Should().BeTrue();

        ProveedorDe(via).Borradores.Should().Be(borradores);
    }

    /// <summary>
    /// La persona cambia de carpeta o Graph se agota cuando la credencial ya se ha renovado: queda guardada, porque el refresh
    /// token anterior puede haber dejado de valer, y no queda pendiente en el circuito, donde bloquearía la nota y el envío.
    /// </summary>
    [Theory]
    [MemberData(nameof(ConsultasQueNoTerminan))]
    public async Task Una_consulta_del_buzon_que_no_termina_guarda_la_credencial_renovada_y_no_bloquea_el_circuito(string consulta, string final)
    {
        await using var circuito = await AbrirAsync(Correo);

        await ConsultarAsync(consulta, final, circuito);

        circuito.ChangeTracker.HasChanges().Should().BeFalse();
        (await RefrescoGuardadoAsync()).Should().Be(Proveedor.RefrescoNuevo);
        (await EscriturasTrasReasignarElHiloEnOtroCircuitoTests.EnviarAsync(
            new CrearNotaInternaConversacionCommand(_hiloId, "Llamar antes de las diez."), circuito, Cartera)).EsExitoso.Should().BeTrue();
        (await EnviarAsync(Correo, circuito)).EsExitoso.Should().BeTrue();
        ProveedorDe(Correo).Renovaciones.Should().Be(1, "el envío usa el token que guardó la consulta");
        await using var lectura = CrearContexto(_tenant);
        (await SalientesAsync(lectura)).Should().Be(1);
        (await lectura.NotasInternasConversacion.CountAsync(n => n.ConversacionId == _hiloId)).Should().Be(1);
    }

    [Theory]
    [MemberData(nameof(ConsultasYFinales))]
    public async Task Una_consulta_del_buzon_no_guarda_ni_pierde_otros_cambios_pendientes_del_circuito(string consulta, string final)
    {
        await using var circuito = await AbrirAsync(Correo);
        var ajena = circuito.Conversaciones.Local.Single(c => c.Id == _otroHiloId);
        var ejecutivo = Guid.NewGuid();
        ajena.Asignar(ejecutivo);

        await ConsultarAsync(consulta, final, circuito);

        (await RefrescoGuardadoAsync()).Should().Be(Proveedor.RefrescoNuevo);
        ajena.EjecutivoAsignadoId.Should().Be(ejecutivo);
        circuito.ChangeTracker.Entries().Where(e => e.State != EntityState.Unchanged).Select(e => e.Entity).Should().Equal(ajena);
        await using var lectura = CrearContexto(_tenant);
        (await lectura.Conversaciones.SingleAsync(c => c.Id == _otroHiloId)).EjecutivoAsignadoId.Should().BeNull();
    }

    /// <summary>Otro circuito guarda su renovación mientras este renueva: la suya choca, no pisa la guardada y no queda pendiente.</summary>
    [Theory]
    [InlineData(Carpetas)]
    [InlineData(MensajesDeCarpeta)]
    [InlineData(ComprobarAcceso)]
    public async Task Si_no_se_puede_guardar_la_renovacion_se_suelta_solo_la_credencial(string consulta)
    {
        await using var circuito = await AbrirAsync(Correo);
        var ajena = circuito.Conversaciones.Local.Single(c => c.Id == _otroHiloId);
        ajena.Asignar(Guid.NewGuid());
        ProveedorDe(Correo).AlRenovar = () => RenovarDesdeOtroCircuitoAsync();

        var resultado = await ConsultarAsync(consulta, Termina, circuito);

        resultado!.Error.Codigo.Should().Be(ConcurrenciaOptimista.CodigoConflicto);
        (await RefrescoGuardadoAsync()).Should().Be(RefrescoDeOtroCircuito);
        circuito.ChangeTracker.Entries().Where(e => e.State != EntityState.Unchanged).Select(e => e.Entity).Should().Equal(ajena);

        await circuito.Entry(ajena).ReloadAsync();
        (await EnviarAsync(Correo, circuito)).EsExitoso.Should().BeTrue();
        ProveedorDe(Correo).Renovaciones.Should().Be(1, "el envío usa el token que guardó el otro circuito");
    }

    /// <summary>
    /// Con el mensaje ya aceptado y sin registrar, otra persona añade una nota a la misma conversación. Ni esa nota ni, antes,
    /// la aprobación del recordatorio renuevan la versión, así que el registro no choca. El registro sí la renueva: compara.
    /// </summary>
    [Theory]
    [MemberData(nameof(Vias))]
    public async Task Un_mensaje_ya_aceptado_se_registra_aunque_otra_persona_cree_una_nota_entre_medias(string via)
    {
        await using var circuito = await AbrirAsync(via);
        var inicial = await VersionAsync();
        Guid? alAceptar = null;
        ProveedorDe(via).AlAceptar = async () =>
        {
            await using var otro = CrearContexto(_tenant);
            (await EscriturasTrasReasignarElHiloEnOtroCircuitoTests.EnviarAsync(
                new CrearNotaInternaConversacionCommand(_hiloId, "Llamar antes de las diez."), otro, Cartera)).EsExitoso.Should().BeTrue();
            alAceptar = await VersionAsync();
        };

        (await EnviarAsync(via, circuito)).EsExitoso.Should().BeTrue();

        alAceptar.Should().Be(inicial, "comparar la versión no la renueva");
        (await VersionAsync()).Should().NotBe(inicial, "registrar el mensaje sí escribe la conversación");
        await using var lectura = CrearContexto(_tenant);
        (await SalientesAsync(lectura)).Should().Be(1);
        (await lectura.NotasInternasConversacion.CountAsync(n => n.ConversacionId == _hiloId)).Should().Be(1);
    }

    /// <summary>La credencial que renovó un envío rechazado no queda como cambio ajeno: el reintento en el mismo circuito sale.</summary>
    [Theory]
    [MemberData(nameof(Vias))]
    public async Task Tras_un_rechazo_del_proveedor_el_reintento_en_el_mismo_circuito_sale(string via)
    {
        await using var circuito = await AbrirAsync(via);
        ProveedorDe(via).RechazaElSiguiente = true;
        (await EnviarAsync(via, circuito)).EsFallido.Should().BeTrue();
        ProveedorDe(via).Aceptados.Should().Be(0);

        (await EnviarAsync(via, circuito)).EsExitoso.Should().BeTrue();

        ProveedorDe(via).Aceptados.Should().Be(1);
        await using var lectura = CrearContexto(_tenant);
        (await SalientesAsync(lectura)).Should().Be(1);
    }

    /// <summary>
    /// El circuito ya tenía cargada la credencial que otro renovó: el mensaje sale con el token guardado, sin volver a canjear el
    /// refresh token viejo, y su registro no choca con esa renovación.
    /// </summary>
    [Theory]
    [MemberData(nameof(ViasDeCorreo))]
    public async Task Con_la_credencial_renovada_por_otro_circuito_el_mensaje_sale_con_la_guardada_y_se_registra(string via)
    {
        await using var circuito = await AbrirAsync(via);
        await circuito.CredencialesIntegracion.LoadAsync();
        await RenovarDesdeOtroCircuitoAsync();

        (await EnviarAsync(via, circuito)).EsExitoso.Should().BeTrue();

        ProveedorDe(via).Renovaciones.Should().Be(0, "el token que guardó el otro circuito sigue vigente");
        ProveedorDe(via).Aceptados.Should().Be(1);
        await using var lectura = CrearContexto(_tenant);
        (await SalientesAsync(lectura)).Should().Be(1);
        (await RefrescoGuardadoAsync()).Should().Be(RefrescoDeOtroCircuito);
    }

    [Theory]
    [MemberData(nameof(ViasDeCorreo))]
    public async Task Si_el_token_que_guardo_otro_circuito_ya_ha_caducado_se_canjea_su_refresh_token_y_no_el_cargado(string via)
    {
        await using var circuito = await AbrirAsync(via);
        await circuito.CredencialesIntegracion.LoadAsync();
        await RenovarDesdeOtroCircuitoAsync(caducado: true);

        (await EnviarAsync(via, circuito)).EsExitoso.Should().BeTrue();

        ProveedorDe(via).RefrescosCanjeados.Should().Equal(RefrescoDeOtroCircuito);
        await using var lectura = CrearContexto(_tenant);
        (await SalientesAsync(lectura)).Should().Be(1);
        (await RefrescoGuardadoAsync()).Should().Be(Proveedor.RefrescoNuevo);
    }

    /// <summary>Microsoft ya ha canjeado el refresh token anterior: que después rechace el mensaje no puede perder el nuevo.</summary>
    [Theory]
    [MemberData(nameof(ViasDeCorreo))]
    public async Task Un_envio_rechazado_deja_guardada_la_credencial_que_renovo(string via)
    {
        await using var circuito = await AbrirAsync(via);
        ProveedorDe(via).RechazaElSiguiente = true;

        (await EnviarAsync(via, circuito)).EsFallido.Should().BeTrue();

        (await RefrescoGuardadoAsync()).Should().Be(Proveedor.RefrescoNuevo);
        (await EnviarAsync(via, circuito)).EsExitoso.Should().BeTrue();
        ProveedorDe(via).Renovaciones.Should().Be(1, "el reintento usa el token que guardó el envío rechazado");
    }

    /// <summary>
    /// Otro circuito guarda su renovación mientras este envío renueva: el choque salta con el mensaje sin salir, no al
    /// registrarlo, y el reintento sale con la credencial guardada.
    /// </summary>
    [Theory]
    [MemberData(nameof(ViasDeCorreo))]
    public async Task Si_otro_circuito_renueva_a_la_vez_el_choque_es_antes_de_enviar_y_el_reintento_sale(string via)
    {
        await using var circuito = await AbrirAsync(via);
        ProveedorDe(via).AlRenovar = () => RenovarDesdeOtroCircuitoAsync();

        var resultado = await EnviarAsync(via, circuito);

        resultado.EsFallido.Should().BeTrue();
        resultado.Error.Codigo.Should().Be(ConcurrenciaOptimista.CodigoConflicto);
        ProveedorDe(via).Aceptados.Should().Be(0);
        (await EnviarAsync(via, circuito)).EsExitoso.Should().BeTrue();
        ProveedorDe(via).Renovaciones.Should().Be(1);
        await using var lectura = CrearContexto(_tenant);
        (await SalientesAsync(lectura)).Should().Be(1);
        (await RefrescoGuardadoAsync()).Should().Be(RefrescoDeOtroCircuito);
    }

    /// <summary>
    /// Con un entrante de fecha futura, registrar la respuesta no cambia ningún otro dato de la conversación, pero renueva su
    /// versión: el primer guardado choca y el siguiente lo registra sobre lo que guardó la otra persona.
    /// </summary>
    [Theory]
    [InlineData(Correo)]
    [InlineData(WhatsApp)]
    public async Task Con_un_entrante_de_fecha_futura_el_mensaje_aceptado_se_registra_aunque_otra_persona_guarde_la_conversacion(string via)
    {
        await using var circuito = await AbrirAsync(via);
        await using (var entrada = CrearContexto(_tenant))
        {
            var hilo = await entrada.Conversaciones.Include(c => c.Mensajes).SingleAsync(c => c.Id == _hiloId);
            hilo.AgregarMensaje(DireccionMensaje.Entrante, hilo.Canal, via == WhatsApp ? "+34600000000" : "contacto@ejemplo.es",
                "Con el reloj adelantado", DateTime.UtcNow.AddHours(2), "entrante-futuro");
            await entrada.SaveChangesAsync();
        }

        var ejecutivo = Guid.NewGuid();
        Guid? alAceptar = null;
        ProveedorDe(via).AlAceptar = async () =>
        {
            await using var otro = CrearContexto(_tenant);
            (await otro.Conversaciones.SingleAsync(c => c.Id == _hiloId)).Asignar(ejecutivo);
            await otro.SaveChangesAsync();
            alAceptar = await VersionAsync();
        };

        (await EnviarAsync(via, circuito)).EsExitoso.Should().BeTrue();

        await using var lectura = CrearContexto(_tenant);
        (await SalientesAsync(lectura)).Should().Be(1);
        (await lectura.Conversaciones.SingleAsync(c => c.Id == _hiloId)).EjecutivoAsignadoId.Should().Be(ejecutivo);
        (await VersionAsync()).Should().NotBe(alAceptar!.Value, "quien decidió sin ver el mensaje registrado no debe poder guardar");
    }

    private async Task RenovarDesdeOtroCircuitoAsync(bool caducado = false)
    {
        await using var otro = CrearContexto(_tenant);
        var credencial = await otro.CredencialesIntegracion.SingleAsync(c => c.ConexionIntegracionId == _buzonId);
        credencial.ActualizarRefreshToken(RefrescoDeOtroCircuito);
        credencial.ActualizarAccessTokenCacheado("token-de-otro-circuito", DateTime.UtcNow.AddHours(caducado ? -1 : 1));
        await otro.SaveChangesAsync();
    }

    private async Task NadaHaSalidoAsync(string via, Result resultado)
    {
        resultado.EsFallido.Should().BeTrue();
        resultado.Error.Codigo.Should().Be("Conversacion.CambiosSinGuardar");
        ProveedorDe(via).Aceptados.Should().Be(0);
        await using var lectura = CrearContexto(_tenant);
        (await SalientesAsync(lectura)).Should().Be(0);
        (await lectura.Conversaciones.SingleAsync(c => c.Id == _otroHiloId)).EjecutivoAsignadoId.Should().BeNull();
        if (via == Recordatorio)
            (await lectura.PropuestasRecordatorioConversacion.SingleAsync()).Estado
                .Should().Be(EstadoPropuestaRecordatorio.Pendiente, "se puede volver a aprobar");
    }

    private Task<int> SalientesAsync(CaeManagerDbContext lectura) =>
        lectura.Mensajes.CountAsync(m => m.ConversacionId == _hiloId && m.Direccion == DireccionMensaje.Saliente);

    private async Task<Guid> VersionAsync()
    {
        await using var lectura = CrearContexto(_tenant);
        return (await lectura.Conversaciones.SingleAsync(c => c.Id == _hiloId)).Version;
    }

    private async Task<string> RefrescoGuardadoAsync()
    {
        await using var lectura = CrearContexto(_tenant);
        return (await lectura.CredencialesIntegracion.SingleAsync(c => c.ConexionIntegracionId == _buzonId)).RefreshToken;
    }

    private static TheoryData<string, string> Combinar(params string[] finales)
    {
        var casos = new TheoryData<string, string>();
        foreach (var consulta in new[] { Carpetas, MensajesDeCarpeta, ComprobarAcceso })
            foreach (var final in finales)
                casos.Add(consulta, final);
        return casos;
    }

    /// <summary>
    /// La consulta renueva la credencial y Graph responde según <paramref name="final"/>. Con <see cref="SeCancelaAlRenovar"/> la
    /// persona se va con el token ya canjeado y sin guardar. Null si no llegó a devolver nada.
    /// </summary>
    private async Task<Result?> ConsultarAsync(string consulta, string final, CaeManagerDbContext circuito)
    {
        using var corte = new CancellationTokenSource();
        if (final == SeCancelaAlRenovar)
            ProveedorDe(Correo).AlRenovar = () =>
            {
                corte.Cancel();
                return Task.CompletedTask;
            };
        ProveedorDe(Correo).AlLeerElBuzon = () =>
        {
            if (final == SeCancela)
                corte.Cancel();
            corte.Token.ThrowIfCancellationRequested();

            return final switch
            {
                GraphLanza => throw new HttpRequestException("Graph no responde."),
                GraphFalla => Error.Crear("Proveedor.Fallo", "Graph respondió con un error."),
                _ => null
            };
        };
        IBaseRequest peticion = consulta switch
        {
            Carpetas => new ObtenerEstructuraBuzonQuery(_buzonId),
            MensajesDeCarpeta => new ObtenerMensajesCarpetaQuery(_buzonId, "carpeta-1"),
            ComprobarAcceso => new ComprobarAccesoBuzonQuery(_buzonId),
            _ => throw new ArgumentOutOfRangeException(nameof(consulta), consulta, null)
        };
        var consultar = () => EscriturasTrasReasignarElHiloEnOtroCircuitoTests.EnviarPeticionAsync(
            peticion, circuito, Cartera, ademas: servicios =>
            {
                servicios.AddSingleton(_graph);
                // «Comprobar acceso» es solo del Administrador.
                servicios.AddSingleton(Doble.De<ICurrentUserService>("Administrador"));
            }, cancellationToken: corte.Token);

        switch (final)
        {
            case SeCancela or SeCancelaAlRenovar:
                await consultar.Should().ThrowAsync<OperationCanceledException>("la cancelación llega tal cual a quien la pidió");
                return null;
            case GraphLanza:
                await consultar.Should().ThrowAsync<HttpRequestException>("el fallo original no se tapa");
                return null;
            default:
                return await consultar();
        }
    }

    private Proveedor ProveedorDe(string via) => via == WhatsApp ? (Proveedor)(object)_meta : (Proveedor)(object)_graph;

    /// <summary>El hilo por el que se envía, otro del mismo Cliente empresarial y dos buzones, cargados en el circuito devuelto.</summary>
    private async Task<CaeManagerDbContext> AbrirAsync(string via, params IInterceptor[] delante)
    {
        var ahora = DateTime.UtcNow;
        await using (var siembra = CrearContexto(_tenant))
        {
            // Migrar elige el buzón del Cliente empresarial antes que el general.
            var buzon = Buzon("cae@ejemplo.es", _clienteEmpresarialEnCartera);
            var otroBuzon = Buzon("general@ejemplo.es", null);
            var linea = new ConexionIntegracion("+34600000001", "Línea", _clienteEmpresarialEnCartera, ProveedorIntegracion.WhatsApp);
            (_buzonId, _otroBuzonId) = (buzon.Id, otroBuzon.Id);
            siembra.AddRange(buzon, otroBuzon, linea,
                new CredencialIntegracion(buzon.Id, RefrescoInicial), new CredencialIntegracion(otroBuzon.Id, RefrescoInicial),
                new LineaWhatsApp(linea.Id, "111222333", "waba-1", "+34600000001", "token", ModoAsignacionLinea.GestorFijo, Guid.NewGuid()));

            var otroHilo = new Conversacion("Otro hilo", _clienteEmpresarialEnCartera);
            _otroHiloId = otroHilo.Id;
            siembra.Add(otroHilo);

            if (via is WhatsApp or Migracion)
            {
                var hilo = Conversacion.CrearWhatsApp("+34600000000", linea.Id, _clienteEmpresarialEnCartera, null);
                hilo.AgregarMensaje(DireccionMensaje.Entrante, CanalConversacion.WhatsApp, "+34600000000", "Hola",
                    ahora.AddHours(via == WhatsApp ? -1 : -30), "wamid.1");
                _hiloId = hilo.Id;
                siembra.Add(hilo);
            }
            else
            {
                var hilo = await siembra.Conversaciones.SingleAsync(c => c.Id == _conversacionId);
                hilo.AsociarConexion(buzon.Id, "hilo-1");
                var entrante = hilo.AgregarMensaje(DireccionMensaje.Entrante, CanalConversacion.Correo, "contacto@ejemplo.es", "Hola", ahora.AddMinutes(-1), "msg-1");
                _hiloId = hilo.Id;
                if (via == CorreoDeVega)
                {
                    var deVega = RespuestaSugerida.DeVega(hilo.Id, entrante.Id, Texto, Guid.NewGuid(), ahora);
                    deVega.Insertar().EsExitoso.Should().BeTrue();
                    deVega.Confirmar(Guid.NewGuid(), ahora).EsExitoso.Should().BeTrue();
                    _respuestaDeVegaId = deVega.Id;
                    siembra.Add(deVega);
                }

                if (via == Recordatorio)
                {
                    hilo.CambiarEstado(EstadoConversacion.EsperandoRespuestaExterna, ahora.AddDays(-20)).EsExitoso.Should().BeTrue();
                    var propuesta = PropuestaRecordatorioConversacion.ProponerSiCorresponde(hilo, ahora, new CalendarioLaboralOperadorCae([]))!;
                    _propuestaId = propuesta.Id;
                    siembra.Add(propuesta);
                }
            }

            await siembra.SaveChangesAsync();
        }

        var circuito = CrearContexto(new TenantActualAmbiental { TenantId = _tenant }, delante, []);
        await circuito.Conversaciones.LoadAsync();
        return circuito;
    }

    private static ConexionIntegracion Buzon(string direccion, Guid? clienteEmpresarialId)
    {
        var buzon = new ConexionIntegracion(direccion, "Buzón CAE", clienteEmpresarialId);
        buzon.FijarIdentidadBuzon("identidad-" + direccion);
        buzon.MarcarIdentidadVerificada(DateTime.UtcNow);
        return buzon;
    }

    private ICommandBase Peticion(string via) => via switch
    {
        Correo => new ResponderConversacionCommand(_hiloId, Texto, VersionAsync().GetAwaiter().GetResult()),
        CorreoDeVega => new ResponderConversacionCommand(_hiloId, Texto, VersionAsync().GetAwaiter().GetResult(), RespuestaSugeridaId: _respuestaDeVegaId),
        WhatsApp => new ResponderConversacionWhatsAppCommand(_hiloId, Texto, VersionAsync().GetAwaiter().GetResult()),
        Migracion => new MigrarConversacionACorreoCommand(_hiloId, "contacto@ejemplo.es", Texto),
        // La pantalla acaba de leer la propuesta: lo que se mide aquí es lo que el circuito tenía sin guardar.
        Recordatorio => new AprobarRecordatorioConversacionCommand(_hiloId, _propuestaId, Texto, VersionAsync().GetAwaiter().GetResult()),
        _ => throw new ArgumentOutOfRangeException(nameof(via), via, null)
    };

    /// <param name="trasRegistrarLaSalida">Se ejecuta entre la apertura de la puerta y la comprobación pegada al envío.</param>
    private Task<Result> EnviarAsync(string via, CaeManagerDbContext circuito, Action? trasRegistrarLaSalida = null) =>
        EscriturasTrasReasignarElHiloEnOtroCircuitoTests.EnviarAsync(Peticion(via), circuito, Cartera, ademas: servicios =>
        {
            servicios.AddSingleton(_graph);
            servicios.AddSingleton(_meta);
            if (trasRegistrarLaSalida is not null)
            {
                var real = (IRegistroExportacionService)servicios.Last(s => s.ServiceType == typeof(IRegistroExportacionService)).ImplementationInstance!;
                servicios.AddSingleton<IRegistroExportacionService>(new RegistroConAviso(real, trasRegistrarLaSalida));
            }
        });

    private sealed class RegistroConAviso(IRegistroExportacionService real, Action alTerminar) : IRegistroExportacionService
    {
        public async Task RegistrarAsync(
            string entidadTipo, int filas, IReadOnlyDictionary<string, string> criterios, CancellationToken cancellationToken = default)
        {
            await real.RegistrarAsync(entidadTipo, filas, criterios, cancellationToken);
            alTerminar();
        }
    }

    /// <summary>
    /// Microsoft 365 o Meta. Como el cliente real de Graph, la respuesta directa sale en una sola llamada, sin
    /// identificador; la que lleva la marca de contenido de Vega y el mensaje nuevo son un borrador. En las tres, la puerta del
    /// Command se pasa justo antes de enviar. <see cref="AlAceptar"/> ocurre con el mensaje ya fuera y sin registrar.
    /// </summary>
    public class Proveedor : DispatchProxy
    {
        public const string RefrescoNuevo = "refresco-nuevo";

        public int Aceptados { get; private set; }

        public bool RechazaElSiguiente { get; set; }

        public int Borradores { get; private set; }

        public int Renovaciones => RefrescosCanjeados.Count;

        /// <summary>El refresh token de cada canje, en orden.</summary>
        public List<string> RefrescosCanjeados { get; } = [];

        public Func<Task>? AlAceptar { get; set; }

        public Action? AlCrearElBorrador { get; set; }

        /// <summary>Con el token ya canjeado en Microsoft y antes de que TALVEG lo reciba.</summary>
        public Func<Task>? AlRenovar { get; set; }

        /// <summary>Lo que pasa al leer el buzón: lanza, o devuelve el error de Graph; null si responde bien.</summary>
        public Func<Error?>? AlLeerElBuzon { get; set; }

        protected override object? Invoke(MethodInfo? metodo, object?[]? argumentos)
        {
            var puerta = argumentos!.OfType<Func<CancellationToken, Task<bool>>>().SingleOrDefault();
            return metodo!.Name switch
            {
                nameof(IMicrosoft365GraphClient.RefrescarTokensAsync) => RenovarAsync(argumentos!.OfType<string>().Single()),
                nameof(IMicrosoft365GraphClient.ListarCarpetasAsync) => LeerAsync<IReadOnlyList<CarpetaGraphDto>>([]),
                nameof(IMicrosoft365GraphClient.ListarMensajesAsync) => LeerAsync<IReadOnlyList<MensajeResumenGraphDto>>([]),
                nameof(IMicrosoft365GraphClient.ObtenerIdentidadBuzonAsync) => LeerAsync("identidad-cae@ejemplo.es"),
                nameof(IMicrosoft365GraphClient.EnviarRespuestaAsync) => argumentos!.OfType<bool>().Single()
                    ? EnviarBorradorAsync<string?>("borrador-1", puerta!)
                    : EnviarDirectaAsync<string?>(null, puerta!),
                nameof(IMicrosoft365GraphClient.EnviarNuevoMensajeAsync) =>
                    EnviarBorradorAsync(new MensajeEnviadoGraphDto("borrador-1", "hilo-nuevo"), puerta!),
                nameof(IWhatsAppCloudApiClient.EnviarTextoAsync) => AceptarAsync("wamid.enviado"),
                _ => throw new NotSupportedException($"El proveedor de prueba no responde a {metodo.Name}.")
            };
        }

        private async Task<Result<TokensGraphDto>> RenovarAsync(string refresco)
        {
            RefrescosCanjeados.Add(refresco);
            if (AlRenovar is not null)
                await AlRenovar();
            return Result.Exito(new TokensGraphDto("token", RefrescoNuevo, DateTime.UtcNow.AddHours(1)));
        }

        private async Task<Result<T>> LeerAsync<T>(T respuesta)
        {
            await Task.Yield();
            return AlLeerElBuzon?.Invoke() is { } error ? Result.Fallo<T>(error) : Result.Exito(respuesta);
        }

        private async Task<Result<T>> EnviarBorradorAsync<T>(T respuesta, Func<CancellationToken, Task<bool>> puerta)
        {
            Borradores++;
            AlCrearElBorrador?.Invoke();
            return await EnviarDirectaAsync(respuesta, puerta);
        }

        private async Task<Result<T>> EnviarDirectaAsync<T>(T respuesta, Func<CancellationToken, Task<bool>> puerta)
        {
            return await puerta(CancellationToken.None)
                ? await AceptarAsync(respuesta)
                : Result.Fallo<T>(Error.Crear("Proveedor.NoEnviado", "La puerta no dejó salir el mensaje."));
        }

        private async Task<Result<T>> AceptarAsync<T>(T respuesta)
        {
            if (RechazaElSiguiente)
            {
                RechazaElSiguiente = false;
                return Result.Fallo<T>(Error.Crear("Proveedor.Rechazado", "El proveedor no aceptó el mensaje."));
            }

            Aceptados++;
            if (AlAceptar is not null)
                await AlAceptar();
            return Result.Exito(respuesta);
        }
    }
}
