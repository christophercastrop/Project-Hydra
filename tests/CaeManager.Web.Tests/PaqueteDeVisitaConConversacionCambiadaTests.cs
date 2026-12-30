using System.Text;
using CaeManager.Application.Common;
using CaeManager.Application.Comunicaciones.Commands.DescartarSugerenciaVisita;
using CaeManager.Application.Comunicaciones.Eventos;
using CaeManager.Application.Documentos.Acreditacion;
using CaeManager.Application.Plataforma;
using CaeManager.Application.Visitas.AltaDeVisita;
using CaeManager.Application.Visitas.Antelacion;
using CaeManager.Application.Visitas.Commands.CrearVisita;
using CaeManager.Application.Visitas.Eventos;
using CaeManager.Application.Visitas.PaqueteDocumental;
using CaeManager.Domain.Auditoria;
using CaeManager.Domain.Centros;
using CaeManager.Domain.Common;
using CaeManager.Domain.Comunicaciones;
using CaeManager.Domain.Documentos;
using CaeManager.Domain.Empresas;
using CaeManager.Domain.Operaciones;
using CaeManager.Domain.Trabajadores;
using CaeManager.Domain.Visitas;
using CaeManager.Infrastructure.Autorizacion;
using CaeManager.Infrastructure.MultiTenancy;
using CaeManager.Infrastructure.Persistence;
using CaeManager.Infrastructure.Persistence.Interceptors;
using CaeManager.Infrastructure.Persistence.Repositories;
using FluentAssertions;
using FluentAssertions.Execution;
using MediatR;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging;
using Xunit;
using Doble = CaeManager.Web.Tests.LecturasTrasUnCambioDeOtroCircuitoTests.Doble;

namespace CaeManager.Web.Tests;

/// <summary>
/// Crear una Visita desde una Conversación deja en ella el paquete documental aunque la Conversación haya cambiado en la
/// base después de que el circuito la cargara: el contexto de datos vive lo que el circuito y EF no refresca lo que ya
/// rastrea. Pero solo si, con lo guardado, sigue siendo la Conversación que se autorizó y la alcanza quien crea la Visita: el
/// paquete puede llevar aptitudes médicas y no puede acabar en el hilo de otro Cliente empresarial. Lo mismo vale para el
/// evento de Visita creada. Si el cambio se ve antes de resolver la sugerencia, no se crea nada y el intento siguiente crea
/// una sola Visita; si llega después, la Visita ya está creada y solo se queda sin paquete o sin evento.
///
/// <para>
/// Usa el Command, el servicio, el repositorio y el alcance reales sobre dos contextos con la misma base, con el interceptor
/// que renueva la versión; por eso vive aquí, donde está el <see cref="CaeManagerDbContext"/> real. Quien crea la Visita es
/// una Gestora CAE con dos operaciones acotadas cada una a un Cliente empresarial; hay un tercero que no alcanza.
/// </para>
/// </summary>
public sealed class PaqueteDeVisitaConConversacionCambiadaTests : IAsyncLifetime
{
    private static readonly string[] Tablas =
    [
        "Empresas", "RelacionesEmpresariales", "Centros", "Trabajadores", "TiposDocumento", "TiposDocumentoCentros", "Documentos", "Visitas",
        "VisitasTrabajadores", "Conversaciones", "Mensajes", "AdjuntosMensaje", "ParticipantesConversacion",
        "CambiosEstadoConversacion", "EventosConversacion", "SugerenciasVisitaCorreo", "Asignaciones", "Gestiones",
        "AsignacionesOperacion", "AsignacionesCartera", "DelegacionesTenant", "DocumentosGenerados", "PlantillasElemento"
    ];

    // Sin claves ajenas: solo se crean las tablas que usa el alta.
    private readonly SqliteConnection _conexion = new("Data Source=:memory:;Foreign Keys=False");
    private readonly Guid _tenant = Guid.NewGuid();
    private readonly Empresa _empresa = new("Contratista Demo SL", "B12345674");
    private readonly Centro _centro;
    private readonly Trabajador _trabajador;
    private readonly Guid _gestora = Guid.NewGuid();
    private readonly Empresa _clienteEmpresarial = Empresa.CrearComoCliente("Titular Demo SL", "B00000018", false, null, null);
    private readonly Empresa _otroClienteVisible = Empresa.CrearComoCliente("Otro Titular Demo SL", "B00000026", false, null, null);
    private readonly Empresa _clienteFueraDeCartera = Empresa.CrearComoCliente("Titular Ajeno Demo SL", "B00000034", false, null, null);
    private readonly Conversacion _conversacion;
    private readonly Conversacion _conversacionDeDestino;
    private readonly SugerenciaVisitaCorreo _sugerencia;
    private readonly AlmacenamientoEnMemoria _almacenamiento = new();
    private readonly RegistroDeAccesos _accesos = new();
    private readonly List<string> _avisos = [];
    private readonly Dictionary<Guid, Guid> _carteraPorCliente = [];

    /// <summary>Por cada evento publicado, si el contexto del circuito tenía entonces algo sin guardar.</summary>
    private readonly List<bool> _pendienteAlPublicar = [];

    /// <summary>Lo que hace otra persona con el evento ya autorizado y todavía sin escribir.</summary>
    private Func<Task>? _alPublicar;

    /// <summary>Lo que hace otra persona nada más decidirse, con la Visita ya guardada, que el evento procede.</summary>
    private Func<Task>? _trasDecidirElEvento;

    public PaqueteDeVisitaConConversacionCambiadaTests()
    {
        _conversacion = new Conversacion("Solicitud de visita", _clienteEmpresarial.Id);
        _conversacionDeDestino = new Conversacion("Hilo de destino", _clienteEmpresarial.Id);
        _centro = new Centro(_clienteEmpresarial.Id, _empresa.Id, "Nave Norte");
        _trabajador = Trabajador.DeEmpresa(_empresa.Id, "Ana", "Prueba", "12345678Z");
        var solicitud = _conversacion.AgregarMensaje(
            DireccionMensaje.Entrante, _conversacion.Canal, "coordinacion@ejemplo.test", "<p>Solicitud</p>", DateTime.UtcNow.AddHours(-2));
        _sugerencia = new SugerenciaVisitaCorreo(solicitud.Id, _centro.Id, Hoy.AddDays(1), Hoy.AddDays(2), "Visita", 90, 90, 90);
    }

    private static DateOnly Hoy => DiaDeNegocio.Hoy();

    public async Task InitializeAsync()
    {
        await _conexion.OpenAsync();
        // La usan restricciones de Documentos y Conversaciones; es de PostgreSQL.
        _conexion.CreateFunction("num_nonnulls", (object?[] valores) => valores.Count(v => v is not null and not DBNull), isDeterministic: true);
        await using var contexto = CrearContexto();
        var guion = contexto.Database.GenerateCreateScript();
        foreach (var tabla in Tablas)
        {
            var inicio = guion.IndexOf($"CREATE TABLE \"{tabla}\"", StringComparison.Ordinal);
            inicio.Should().BeGreaterThanOrEqualTo(0, $"el guion generado debe incluir la tabla {tabla}");
            await using var orden = _conexion.CreateCommand();
            // El número de ticket lo pone un disparador de PostgreSQL; aquí se queda en su valor por defecto.
            orden.CommandText = guion[inicio..(guion.IndexOf("\n);", inicio, StringComparison.Ordinal) + 3)]
                .Replace("\"NumeroTicket\" > 0", "\"NumeroTicket\" >= 0", StringComparison.Ordinal);
            await orden.ExecuteNonQueryAsync();
        }

        var tipo = new TipoDocumento("Formación", null, aplicaVencimientoAutomatico: false, 1, AmbitoAplicacion.Trabajador);
        contexto.AddRange(Cartera(_clienteEmpresarial).Concat(Cartera(_otroClienteVisible)));
        contexto.AddRange(
            _clienteEmpresarial, _otroClienteVisible, _clienteFueraDeCartera, _conversacionDeDestino, _empresa, _centro, _trabajador, tipo, _conversacion, _sugerencia,
            Documento.DeTrabajador(_trabajador.Id, tipo.Id, Hoy.AddMonths(-1), VigenciaDocumento.VenceEl(Hoy.AddYears(1)), "formacion.pdf"));
        await contexto.SaveChangesAsync();
    }

    public async Task DisposeAsync() => await _conexion.DisposeAsync();

    /// <summary>La cartera es siempre el Tenant entero: a un solo Cliente empresarial la acota la operación.</summary>
    private object[] Cartera(Empresa clienteEmpresarial)
    {
        var ahora = DateTime.UtcNow.AddMinutes(-1);
        var operacion = AsignacionOperacion.Interna(
            _tenant, ServicioCae.Outbound, AmbitoAsignacion.DeRelacionCliente(clienteEmpresarial.Id), ahora, null, ahora);
        var cartera = AsignacionCartera.Interna(operacion, _gestora, AmbitoAsignacion.Universal, ahora, null, ahora);
        _carteraPorCliente[clienteEmpresarial.Id] = cartera.Id;
        return [operacion, cartera];
    }

    [Fact]
    public async Task Sin_cambios_de_nadie_el_paquete_queda_en_la_Conversacion()
    {
        await using var circuito = CrearContexto();

        await CrearVisitaAsync(circuito);

        await ComprobarPaqueteAdjuntoAsync(entrantes: 1);
    }

    [Fact]
    public async Task Un_correo_que_entro_despues_de_cargar_la_Conversacion_no_deja_la_Visita_sin_paquete()
    {
        await using var circuito = CrearContexto();
        await new ConversacionRepository(circuito).ObtenerPorIdAsync(_conversacion.Id);
        await EntraOtroCorreoAsync();

        await CrearVisitaAsync(circuito);

        await ComprobarPaqueteAdjuntoAsync(entrantes: 2);
    }

    [Fact]
    public async Task Un_correo_que_entra_mientras_se_arma_el_paquete_no_deja_la_Visita_sin_paquete()
    {
        await using var circuito = CrearContexto();
        _almacenamiento.AlAbrir = EntraOtroCorreoAsync;

        await CrearVisitaAsync(circuito);

        await ComprobarPaqueteAdjuntoAsync(entrantes: 2);
    }

    [Fact]
    public async Task Un_correo_que_entra_en_el_propio_guardado_no_deja_la_Visita_sin_paquete()
    {
        await using var circuito = CrearContexto(new AntesDeGuardar<Mensaje>(EntraOtroCorreoAsync));

        await CrearVisitaAsync(circuito);

        await ComprobarPaqueteAdjuntoAsync(entrantes: 2);
        _almacenamiento.ZipsGuardados.Should().Be(1, "el reintento usa el mismo zip");
    }

    [Fact]
    public async Task Si_el_reintento_tambien_choca_no_se_insiste_y_queda_avisado()
    {
        // La versión lo detecta las dos veces: no se pisa lo que guardó el otro y el fallo consta en el registro.
        await using var circuito = CrearContexto(new AntesDeGuardar<Mensaje>(EntraOtroCorreoAsync, veces: 2));

        await CrearVisitaAsync(circuito);

        await ComprobarSinPaqueteAsync(nameof(DbUpdateConcurrencyException), conEvento: true);
        (await LeerConversacionAsync()).Mensajes.Should().HaveCount(3, "los correos que guardó el otro se conservan");
    }

    [Fact]
    public async Task Una_reasignacion_en_el_propio_guardado_no_deja_el_paquete_en_el_hilo_de_otro_Cliente_empresarial()
    {
        await using var circuito = CrearContexto(new AntesDeGuardar<Mensaje>(() => ReasignarAsync(_clienteFueraDeCartera)));

        await CrearVisitaAsync(circuito);

        await ComprobarSinPaqueteAsync("fuera del alcance");
    }

    [Fact]
    public async Task Una_reasignacion_en_el_propio_guardado_a_otro_Cliente_empresarial_que_alcanza_tampoco_se_adjunta()
    {
        // El reintento compara con el destino que se autorizó, no con el que encuentra.
        await using var circuito = CrearContexto(new AntesDeGuardar<Mensaje>(() => ReasignarAsync(_otroClienteVisible)));

        await CrearVisitaAsync(circuito);

        await ComprobarSinPaqueteAsync("cambió de Cliente empresarial");
    }

    [Fact]
    public async Task Reasignada_antes_del_alta_con_la_Conversacion_desfasada_en_el_circuito_no_se_crea_nada()
    {
        // El circuito la ve todavía como estaba al cargarla; se decide con lo guardado, antes de resolver la sugerencia.
        await using var circuito = CrearContexto();
        await new ConversacionRepository(circuito).ObtenerPorIdAsync(_conversacion.Id);
        await ReasignarAsync(_clienteFueraDeCartera);

        await ComprobarNadaCreadoAsync(circuito, await IntentarAsync(circuito), "fuera del alcance");
    }

    /// <summary>ConcurrenciaBehavior convierte la excepción en el conflicto de siempre.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Reasignada_en_el_propio_guardado_de_la_Visita_no_se_crea_nada_y_el_intento_siguiente_crea_una(bool asignando)
    {
        await using var circuito = CrearContexto(new AntesDeGuardar<Visita>(() => ReasignarAsync(_otroClienteVisible)));

        await circuito.Invoking(c => IntentarAsync(c, asignando: asignando)).Should().ThrowAsync<DbUpdateConcurrencyException>(
            "la autorizó con el Cliente empresarial anterior");

        (await LeerConversacionAsync()).ClienteId.Should().Be(_otroClienteVisible.Id, "control: la reasignación consta");
        await ComprobarNadaGuardadoAsync(circuito, motivo: null);

        await ComprobarQueSoloSeCreaSinSuConversacionAsync(circuito, asignando);
    }

    /// <summary>Aceptarla sin su conversación también atiende la sugerencia, y esa conversación la lleva ya otra persona.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Aceptada_sin_su_conversacion_y_reasignada_en_el_propio_guardado_tampoco_se_crea_nada(bool asignando)
    {
        await ReasignarAsync(_otroClienteVisible);
        await using var circuito = CrearContexto(new AntesDeGuardar<Visita>(() => ReasignarAsync(_clienteFueraDeCartera)));

        await circuito.Invoking(c => IntentarAsync(c, asignando: asignando, sinSuConversacion: true)).Should().ThrowAsync<DbUpdateConcurrencyException>();

        (await LeerConversacionAsync()).ClienteId.Should().Be(_clienteFueraDeCartera.Id, "control: la reasignación consta");
        await ComprobarNadaGuardadoAsync(circuito, motivo: "sin su conversación");
    }

    /// <summary>
    /// El margen de la Visita se cuenta desde el primer entrante del hilo. Si en el propio guardado le llegan los mensajes de
    /// otra conversación, más antiguos que los suyos, ese primer entrante ya es otro y ningún otro dato del hilo cambia.
    /// </summary>
    [Fact]
    public async Task Con_mensajes_mas_antiguos_trasladados_en_el_propio_guardado_no_se_crea_la_Visita_con_la_fecha_anterior()
    {
        var antigua = Conversacion.CrearWhatsApp("+34600000000", Guid.NewGuid(), _clienteEmpresarial.Id, null);
        var primera = antigua.AgregarMensaje(
            DireccionMensaje.Entrante, CanalConversacion.WhatsApp, "+34600000000", "Necesitamos una visita", DateTime.UtcNow.AddHours(-5));
        antigua.CambiarEstado(EstadoConversacion.Cerrada).EsExitoso.Should().BeTrue();
        await using (var siembra = CrearContexto())
        {
            siembra.Add(antigua);
            await siembra.SaveChangesAsync();
        }
        await using var circuito = CrearContexto(new AntesDeGuardar<Visita>(() => VincularAsync(antigua.Id, _conversacion.Id)));

        await circuito.Invoking(c => IntentarAsync(c)).Should().ThrowAsync<DbUpdateConcurrencyException>(
            "la fecha de la solicitud se calculó sin los mensajes trasladados");

        (await LeerConversacionAsync()).Mensajes.Should().HaveCount(2, "control: el traslado consta");
        await ComprobarNadaGuardadoAsync(circuito, motivo: null);

        var visitaId = await CrearVisitaAsync(circuito);
        await ComprobarResueltaEnAsync(_conversacion.Id, visitaId);
        await using var comprobacion = CrearContexto();
        (await comprobacion.Visitas.SingleAsync()).FechaHoraSolicitudUtc.Should().Be(primera.FechaUtc);
    }

    [Fact]
    public async Task Reasignada_nada_mas_guardar_la_Visita_a_otro_Cliente_empresarial_que_tambien_alcanza_ni_se_arma_el_paquete()
    {
        // El alta autorizó el envío al primero. Ya estaba guardada: la sugerencia queda resuelta, pero nada más.
        await using var circuito = CrearContexto(new TrasGuardar<Visita>(() => ReasignarAsync(_otroClienteVisible)));

        await CrearVisitaAsync(circuito);

        (await LeerConversacionAsync()).ClienteId.Should().Be(_otroClienteVisible.Id, "control: la reasignación consta");
        await ComprobarSinPaqueteAsync("cambió de Cliente empresarial");
        _accesos.Registrados.Should().BeEmpty("sin armar el paquete no se accede a ningún documento sensible");
        _almacenamiento.ZipsGuardados.Should().Be(0);
    }

    [Fact]
    public async Task Reasignada_antes_del_alta_a_otro_Cliente_empresarial_que_tambien_alcanza_no_se_crea_nada()
    {
        // El circuito la tenía cargada con el primero: alcanzar los dos no basta.
        await using var circuito = CrearContexto();
        await new ConversacionRepository(circuito).ObtenerPorIdAsync(_conversacion.Id);
        await ReasignarAsync(_otroClienteVisible);

        await ComprobarNadaCreadoAsync(circuito, await IntentarAsync(circuito), "cambió de Cliente empresarial");
    }

    [Fact]
    public async Task Con_un_correo_de_fecha_futura_una_reasignacion_en_el_reintento_tampoco_deja_el_paquete()
    {
        // La fecha la pone el proveedor. Con el último mensaje en el futuro, el del paquete no mueve la fecha de la
        // Conversación; aun así renueva su versión, y el guardado choca con la reasignación.
        var intento = 0;
        await using var circuito = CrearContexto(new AntesDeGuardar<Mensaje>(
            () => ++intento == 1 ? EntraOtroCorreoAsync(DateTime.UtcNow.AddDays(1)) : ReasignarAsync(_otroClienteVisible), veces: 2));

        await CrearVisitaAsync(circuito);

        intento.Should().Be(2, "control: el primer guardado chocó y hubo un reintento");
        (await LeerConversacionAsync()).ClienteId.Should().Be(_otroClienteVisible.Id, "control: la reasignación consta");
        await ComprobarSinPaqueteAsync(nameof(DbUpdateConcurrencyException));
    }

    [Fact]
    public async Task Con_un_correo_de_fecha_futura_y_sin_reasignar_el_paquete_se_adjunta()
    {
        await using var circuito = CrearContexto(new AntesDeGuardar<Mensaje>(() => EntraOtroCorreoAsync(DateTime.UtcNow.AddDays(1))));

        await CrearVisitaAsync(circuito);

        await ComprobarPaqueteAdjuntoAsync(entrantes: 2);
    }

    [Fact]
    public async Task Reasignada_mientras_se_arma_a_un_Cliente_empresarial_que_no_alcanza_no_se_adjunta()
    {
        await using var circuito = CrearContexto();
        _almacenamiento.AlAbrir = () => ReasignarAsync(_clienteFueraDeCartera);

        await CrearVisitaAsync(circuito);

        await ComprobarSinPaqueteAsync("fuera del alcance");
    }

    [Fact]
    public async Task Reasignada_mientras_se_arma_a_otro_Cliente_empresarial_que_tambien_alcanza_no_se_adjunta()
    {
        // El paquete se armó para el primero: alcanzar los dos no basta.
        await using var circuito = CrearContexto();
        _almacenamiento.AlAbrir = () => ReasignarAsync(_otroClienteVisible);

        await CrearVisitaAsync(circuito);

        await ComprobarSinPaqueteAsync("cambió de Cliente empresarial");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Absorbida_mientras_se_arma_no_se_adjunta_ni_en_ella_ni_en_la_de_destino(bool yaCerrada)
    {
        // Vincular una que ya estaba cerrada no cambia su estado, solo su versión.
        await using var circuito = CrearContexto();
        if (yaCerrada)
            await CambiarConversacionAsync(c => c.CambiarEstado(EstadoConversacion.Cerrada).EsExitoso.Should().BeTrue());
        _almacenamiento.AlAbrir = VincularALaDeDestinoAsync;

        await CrearVisitaAsync(circuito);

        await ComprobarSinPaqueteAsync("se vinculó a otra");
    }

    public enum Momento { AntesDeArmar, MientrasSeArma, EnElPropioGuardado }

    [Theory]
    [InlineData(Momento.AntesDeArmar)]
    [InlineData(Momento.MientrasSeArma)]
    [InlineData(Momento.EnElPropioGuardado)]
    public async Task Vinculada_a_otra_reabierta_y_con_otro_correo_tampoco_se_adjunta(Momento momento)
    {
        // Reabierta y con un correo nuevo vuelve a parecer una Conversación cualquiera, pero la solicitud ya está en la otra.
        IInterceptor[] alGuardar = momento switch
        {
            Momento.AntesDeArmar => [new TrasGuardar<Visita>(VincularReabrirYRecibirAsync)],
            Momento.EnElPropioGuardado => [new AntesDeGuardar<Mensaje>(VincularReabrirYRecibirAsync)],
            _ => [],
        };
        await using var circuito = CrearContexto(alGuardar);
        if (momento == Momento.MientrasSeArma)
            _almacenamiento.AlAbrir = VincularReabrirYRecibirAsync;

        await CrearVisitaAsync(circuito);

        await ComprobarSinPaqueteAsync("se vinculó a otra");
        await using (var contexto = CrearContexto())
            (await new ConversacionRepository(contexto).ObtenerAnclaGuardadaAsync(_conversacion.Id))!.Absorbida
                .Should().BeFalse("control: ya no consta como absorbida");
        if (momento == Momento.AntesDeArmar)
            _accesos.Registrados.Should().BeEmpty("sin armar el paquete no se accede a ningún documento sensible");
    }

    [Fact]
    public async Task Si_quien_crea_la_Visita_pierde_el_acceso_mientras_se_arma_no_se_adjunta()
    {
        await using var circuito = CrearContexto();
        _almacenamiento.AlAbrir = async () =>
        {
            await using var otro = CrearContexto();
            foreach (var cartera in await otro.AsignacionesCartera.ToListAsync())
                cartera.Cerrar(MotivoCierreAsignacion.Revocada, DateTime.UtcNow);
            await otro.SaveChangesAsync();
        };

        await CrearVisitaAsync(circuito);

        await ComprobarSinPaqueteAsync("fuera del alcance");
    }

    public enum Cambio { ReasignadaFueraDeCartera, ReasignadaAOtroVisible, Vinculada }

    [Theory]
    [InlineData(Cambio.ReasignadaFueraDeCartera, "fuera del alcance")]
    [InlineData(Cambio.ReasignadaAOtroVisible, "cambió de Cliente empresarial")]
    [InlineData(Cambio.Vinculada, "se vinculó a otra")]
    public async Task Si_cambia_despues_de_adjuntar_el_paquete_no_se_registra_el_evento(Cambio cambio, string motivo)
    {
        await using var circuito = CrearContexto(new TrasGuardar<Mensaje>(() => AplicarAsync(cambio)));

        await CrearVisitaAsync(circuito);

        await using var contexto = CrearContexto();
        (await contexto.Mensajes.CountAsync(m => m.Direccion == DireccionMensaje.Saliente)).Should().Be(1, "control: el paquete ya había salido");
        (await contexto.EventosConversacion.CountAsync(e => e.Tipo == TipoEventoConversacion.VisitaCreada)).Should().Be(0);
        _avisos.Should().ContainSingle().Which.Should().Contain("evento de timeline").And.Contain(motivo).And.NotContain("Demo");
    }

    [Theory]
    [InlineData(Cambio.ReasignadaAOtroVisible, "cambió de Cliente empresarial", false)]
    [InlineData(Cambio.ReasignadaAOtroVisible, "cambió de Cliente empresarial", true)]
    [InlineData(Cambio.Vinculada, "se vinculó a otra", false)]
    [InlineData(Cambio.Vinculada, "se vinculó a otra", true)]
    public async Task Si_cambia_antes_de_resolver_la_sugerencia_no_se_crea_nada_y_el_segundo_intento_crea_una_sola_Visita_y_la_resuelve(
        Cambio cambio, string motivo, bool asignando)
    {
        await using var circuito = CrearContexto();
        var primero = await IntentarAsync(circuito, alCargarLaSugerencia: () => AplicarAsync(cambio), asignando: asignando);
        await ComprobarNadaCreadoAsync(circuito, primero, motivo);

        if (cambio == Cambio.ReasignadaAOtroVisible)
        {
            await ComprobarQueSoloSeCreaSinSuConversacionAsync(circuito, asignando);
            return;
        }

        var visitaId = await CrearVisitaAsync(circuito, asignando: asignando);

        await ComprobarResueltaEnAsync(_conversacionDeDestino.Id, visitaId);
        await ComprobarAsignacionYGestionAsync(asignando, _sugerencia.MensajeId);
    }

    public enum Perdida { ReasignadaFueraDeCartera, CarteraRevocada, Eliminada }

    [Theory]
    [InlineData(Perdida.ReasignadaFueraDeCartera, "fuera del alcance", false)]
    [InlineData(Perdida.ReasignadaFueraDeCartera, "fuera del alcance", true)]
    [InlineData(Perdida.CarteraRevocada, "fuera del alcance", false)]
    [InlineData(Perdida.CarteraRevocada, "fuera del alcance", true)]
    [InlineData(Perdida.Eliminada, "no existe", false)]
    [InlineData(Perdida.Eliminada, "no existe", true)]
    public async Task Si_deja_de_alcanzarla_no_se_crea_nada_y_el_segundo_intento_crea_una_sola_Visita_sin_sugerencia(
        Perdida perdida, string motivo, bool asignando)
    {
        // La Conversación es de un Cliente empresarial y el Centro de otro: perder la Asignación de Cartera del primero no
        // quita el Centro. La Gestora CAE no se queda bloqueada, y la sugerencia sigue pendiente para quien la lleve ahora.
        await ReasignarAsync(_otroClienteVisible);
        await using var circuito = CrearContexto();
        var primero = await IntentarAsync(circuito, alCargarLaSugerencia: () => PerderAsync(perdida), asignando: asignando);
        await ComprobarNadaCreadoAsync(circuito, primero, motivo);

        await CrearVisitaAsync(circuito, asignando: asignando);

        await using var contexto = CrearContexto();
        await ComprobarSugerenciaYEventoAsync(sugerenciaResuelta: false, conEvento: false);
        (await contexto.Mensajes.CountAsync(m => m.Direccion == DireccionMensaje.Saliente)).Should().Be(0);
        _almacenamiento.ZipsGuardados.Should().Be(0);
        await ComprobarAsignacionYGestionAsync(asignando, mensajeOrigenId: null);
    }

    [Fact]
    public async Task Si_pierde_tambien_la_Asignacion_de_Cartera_del_Centro_el_segundo_intento_responde_que_no_existe()
    {
        await using var circuito = CrearContexto();
        var primero = await IntentarAsync(circuito, alCargarLaSugerencia: () => RevocarCarteraAsync(_clienteEmpresarial));
        await ComprobarNadaCreadoAsync(circuito, primero, "fuera del alcance");

        var segundo = await IntentarAsync(circuito);

        segundo.EsFallido.Should().BeTrue();
        segundo.Error.Codigo.Should().Be("Visita.CentroNoEncontrado");
        await using var contexto = CrearContexto();
        (await contexto.Visitas.CountAsync()).Should().Be(0);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Con_cambios_sin_guardar_en_la_Conversacion_no_se_crea_nada_y_al_recargar_la_pagina_se_crea_una_sola_Visita(bool asignando)
    {
        await using (var circuito = CrearContexto())
        {
            var cargada = (await new ConversacionRepository(circuito).ObtenerPorIdAsync(_conversacion.Id))!;
            cargada.CambiarEstado(EstadoConversacion.Cerrada).EsExitoso.Should().BeTrue();

            var primero = await IntentarAsync(circuito, asignando: asignando);

            primero.EsFallido.Should().BeTrue();
            primero.Error.Codigo.Should().Be("Visita.ConversacionCambiada");
            primero.Error.Mensaje.Should().Contain("recarga la página");
            _avisos.Should().ContainSingle().Which.Should().Contain("tiene cambios sin guardar");
            circuito.ChangeTracker.Entries<Visita>().Should().BeEmpty();
            if (!asignando)
                // Sin la operación serializada, que vacía el contexto al fallar, lo pendiente sigue ahí y se vuelve a rechazar.
                (await IntentarAsync(circuito)).EsFallido.Should().BeTrue();
            await using var contexto = CrearContexto();
            (await contexto.Visitas.CountAsync()).Should().Be(0);
            _avisos.Clear();
        }

        // Recargar la página abre otro circuito, con su propio contexto.
        await using var recargado = CrearContexto();
        var visitaId = await CrearVisitaAsync(recargado, asignando: asignando);

        await ComprobarResueltaEnAsync(_conversacion.Id, visitaId);
    }

    [Fact]
    public async Task Si_se_cancela_en_la_comprobacion_posterior_al_guardado_la_Visita_consta_como_creada_y_sin_evento()
    {
        using var peticion = new CancellationTokenSource();
        await using var circuito = CrearContexto(new TrasGuardar<Mensaje>(() =>
        {
            peticion.Cancel();
            return Task.CompletedTask;
        }));

        await CrearVisitaAsync(circuito, cancellationToken: peticion.Token);

        await using var contexto = CrearContexto();
        (await contexto.SugerenciasVisitaCorreo.SingleAsync()).Resuelta.Should().BeTrue();
        (await contexto.Mensajes.CountAsync(m => m.Direccion == DireccionMensaje.Saliente)).Should().Be(1, "control: el paquete ya había salido");
        (await contexto.EventosConversacion.CountAsync(e => e.Tipo == TipoEventoConversacion.VisitaCreada)).Should().Be(0);
        _pendienteAlPublicar.Should().BeEmpty("control: se canceló en la comprobación, antes de publicar");
        _avisos.Should().ContainSingle().Which.Should().Contain("evento de timeline").And.Contain(nameof(OperationCanceledException));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Cargada_cuando_no_la_alcanzaba_y_guardada_a_su_alcance_no_se_crea_nada_y_el_segundo_intento_crea_una_sola_Visita_y_la_resuelve(bool asignando)
    {
        // Crear la Visita sin la sugerencia la dejaría pendiente a su alcance, y confirmarla otra vez crearía la segunda.
        await ReasignarAsync(_clienteFueraDeCartera);
        await using var circuito = CrearContexto();
        await new ConversacionRepository(circuito).ObtenerPorIdAsync(_conversacion.Id);
        await ReasignarAsync(_otroClienteVisible);

        var primero = await IntentarAsync(circuito, asignando: asignando);
        await ComprobarNadaCreadoAsync(circuito, primero, "cambió de Cliente empresarial");

        await ComprobarQueSoloSeCreaSinSuConversacionAsync(circuito, asignando);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Si_recibe_la_Asignacion_de_Cartera_durante_el_alta_no_se_crea_nada_y_el_segundo_intento_crea_una_sola_Visita_y_la_resuelve(bool asignando)
    {
        // La Conversación no cambia: con el alcance ya calculado no la alcanza, y la comprobación lo recalcula sin dar motivo.
        await ReasignarAsync(_clienteFueraDeCartera);
        await using var circuito = CrearContexto();

        var primero = await IntentarAsync(
            circuito, alCargarLaSugerencia: () => ConcederCarteraAsync(_clienteFueraDeCartera), asignando: asignando);
        await ComprobarNadaCreadoAsync(circuito, primero, motivo: null);

        await ComprobarQueSoloSeCreaSinSuConversacionAsync(circuito, asignando);
    }

    [Fact]
    public async Task Rechazar_el_destino_no_pierde_lo_que_el_circuito_tenia_sin_guardar_en_otra_Conversacion()
    {
        await using var circuito = CrearContexto();
        (await new ConversacionRepository(circuito).ObtenerPorIdAsync(_conversacionDeDestino.Id))!.AsignarCliente(_otroClienteVisible.Id);

        var primero = await IntentarAsync(circuito, alCargarLaSugerencia: () => ReasignarAsync(_otroClienteVisible));

        primero.EsFallido.Should().BeTrue();
        circuito.ChangeTracker.Entries().Where(e => e.State != EntityState.Unchanged).Select(e => e.Entity)
            .Should().ContainSingle("solo queda pendiente lo que ya lo estaba").Which.Should().BeOfType<Conversacion>()
            .Which.Id.Should().Be(_conversacionDeDestino.Id);
        await circuito.SaveChangesAsync();
        await using var contexto = CrearContexto();
        (await contexto.Conversaciones.SingleAsync(c => c.Id == _conversacionDeDestino.Id)).ClienteId.Should().Be(_otroClienteVisible.Id);
        (await contexto.Visitas.CountAsync()).Should().Be(0, "ese otro guardado no escribe nada del alta rechazada");
        (await contexto.SugerenciasVisitaCorreo.SingleAsync()).Resuelta.Should().BeFalse();
    }

    [Fact]
    public async Task Asignando_y_sin_cambios_de_nadie_la_sugerencia_el_paquete_el_evento_y_la_Gestion_quedan_en_la_Conversacion()
    {
        // Es lo que pide la pantalla: el alta va dentro de la operación serializada.
        await using var circuito = CrearContexto();

        await CrearVisitaAsync(circuito, asignando: true);

        await ComprobarPaqueteAdjuntoAsync(entrantes: 1);
        await using var contexto = CrearContexto();
        (await contexto.Gestiones.SingleAsync()).MensajeOrigenId.Should().Be(_sugerencia.MensajeId);
    }

    [Fact]
    public async Task Un_reintento_que_ya_no_alcanza_la_Conversacion_deja_la_sugerencia_pendiente_y_una_sola_Visita()
    {
        // El primer intento la resolvió y se deshizo entero en la base; antes del segundo la reasignan.
        await using var circuito = CrearContexto();

        await CrearVisitaAsync(circuito, asignando: true, trasDeshacerElPrimerIntento: () => ReasignarAsync(_clienteFueraDeCartera));

        await ComprobarSinPaqueteAsync("fuera del alcance", sugerenciaResuelta: false);
        await using var contexto = CrearContexto();
        (await contexto.Gestiones.SingleAsync()).MensajeOrigenId.Should().BeNull();
    }

    [Fact]
    public async Task Si_falla_el_guardado_del_evento_no_queda_pendiente_ni_se_pierde_lo_que_hubiera_sin_guardar_antes_del_alta()
    {
        await using var circuito = CrearContexto(
            new AntesDeGuardar<EventoConversacion>(() => throw new InvalidOperationException("caída simulada")));
        (await new ConversacionRepository(circuito).ObtenerPorIdAsync(_conversacionDeDestino.Id))!.AsignarCliente(_otroClienteVisible.Id);

        await CrearVisitaAsync(circuito);
        // Otro guardado del mismo circuito, que ya no falla.
        await circuito.SaveChangesAsync();

        _pendienteAlPublicar.Should().Equal([false], "control: en este recorrido el alta ya guardó lo que había pendiente antes de publicar");
        await using var contexto = CrearContexto();
        (await contexto.EventosConversacion.CountAsync(e => e.Tipo == TipoEventoConversacion.VisitaCreada)).Should().Be(0);
        (await contexto.Conversaciones.SingleAsync(c => c.Id == _conversacionDeDestino.Id)).ClienteId.Should().Be(_otroClienteVisible.Id);
        (await contexto.Mensajes.CountAsync(m => m.Direccion == DireccionMensaje.Saliente)).Should().Be(1, "control: el paquete ya había salido");
        _avisos.Should().ContainSingle().Which.Should().Contain("evento de Visita creada");
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task Reasignada_despues_de_autorizar_el_evento_no_se_registra(bool enElPropioGuardado, bool aOtroVisible)
    {
        Task Reasignar() => ReasignarAsync(aOtroVisible ? _otroClienteVisible : _clienteFueraDeCartera);
        if (!enElPropioGuardado)
            _alPublicar = Reasignar;
        await using var circuito = enElPropioGuardado
            ? CrearContexto(new AntesDeGuardar<EventoConversacion>(Reasignar))
            : CrearContexto();

        await CrearVisitaAsync(circuito);
        await circuito.SaveChangesAsync();

        _pendienteAlPublicar.Should().ContainSingle("control: el evento llegó a publicarse");
        await using var contexto = CrearContexto();
        (await contexto.EventosConversacion.CountAsync(e => e.Tipo == TipoEventoConversacion.VisitaCreada)).Should().Be(0);
        (await contexto.Mensajes.CountAsync(m => m.Direccion == DireccionMensaje.Saliente)).Should().Be(1, "control: el paquete salió antes de reasignarla");
        _avisos.Should().ContainSingle().Which.Should().Contain("evento de Visita creada").And.NotContain("Demo").And.NotContain("@");
    }

    /// <summary>La versión que viaja con el evento se lee antes de decidir: leída después, sería ya la de la reasignación.</summary>
    [Fact]
    public async Task Reasignada_nada_mas_decidir_que_el_evento_procede_no_se_registra()
    {
        _trasDecidirElEvento = () => ReasignarAsync(_otroClienteVisible);
        await using var circuito = CrearContexto();

        await CrearVisitaAsync(circuito);

        _pendienteAlPublicar.Should().ContainSingle("control: el evento llegó a publicarse");
        await using var contexto = CrearContexto();
        (await contexto.EventosConversacion.CountAsync(e => e.Tipo == TipoEventoConversacion.VisitaCreada)).Should().Be(0);
        (await contexto.Conversaciones.SingleAsync(c => c.Id == _conversacion.Id)).ClienteId
            .Should().Be(_otroClienteVisible.Id, "control: se reasignó");
    }

    [Fact]
    public async Task Un_correo_que_entra_tras_adjuntar_el_paquete_no_deja_la_Conversacion_sin_el_evento()
    {
        await using var circuito = CrearContexto(new TrasGuardar<Mensaje>(EntraOtroCorreoAsync));

        await CrearVisitaAsync(circuito);

        await ComprobarPaqueteAdjuntoAsync(entrantes: 2);
    }

    [Fact]
    public async Task Con_un_Adjunto_cambiado_y_cargado_sin_su_Mensaje_no_se_crea_nada()
    {
        var adjuntoId = await AnadirHijosAsync();
        await using var circuito = CrearContexto();
        var adjunto = (await new AdjuntoMensajeRepository(circuito).ObtenerPorIdAsync(adjuntoId))!;
        adjunto.Descartar(_gestora, DateTime.UtcNow);

        var resultado = await IntentarAsync(circuito);

        resultado.EsFallido.Should().BeTrue();
        resultado.Error.Codigo.Should().Be("Visita.ConversacionCambiada");
        circuito.Entry(adjunto).State.Should().Be(EntityState.Modified, "lo pendiente no se pierde");
        await using var contexto = CrearContexto();
        (await contexto.Visitas.CountAsync()).Should().Be(0);
    }

    [Theory]
    [InlineData(typeof(Mensaje))]
    [InlineData(typeof(AdjuntoMensaje))]
    [InlineData(typeof(ParticipanteConversacion))]
    [InlineData(typeof(CambioEstadoConversacion))]
    public async Task Un_solo_hijo_con_cambios_cuenta_como_pendiente_de_su_Conversacion_y_no_de_otra(Type tipo)
    {
        await AnadirHijosAsync();
        await using var circuito = CrearContexto();
        var repositorio = new ConversacionRepository(circuito);
        await repositorio.ObtenerPorIdAsync(_conversacion.Id);
        await circuito.Set<CambioEstadoConversacion>().Where(c => c.ConversacionId == _conversacion.Id).LoadAsync();
        repositorio.TieneCambiosPendientes(_conversacion.Id).Should().BeFalse("control: recién cargada");

        circuito.ChangeTracker.Entries().First(e => e.Entity.GetType() == tipo).State = EntityState.Modified;

        repositorio.TieneCambiosPendientes(_conversacion.Id).Should().BeTrue();
        repositorio.TieneCambiosPendientes(_conversacionDeDestino.Id).Should().BeFalse();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Descartar_la_sugerencia_se_decide_con_la_Conversacion_guardada_y_no_con_la_del_circuito(bool pierdeElAlcance)
    {
        if (!pierdeElAlcance)
            await ReasignarAsync(_clienteFueraDeCartera);
        await using var circuito = CrearContexto();
        await new ConversacionRepository(circuito).ObtenerPorIdAsync(_conversacion.Id);
        await ReasignarAsync(pierdeElAlcance ? _clienteFueraDeCartera : _clienteEmpresarial);
        var gestora = new Gestora(_gestora, _tenant);

        var resultado = await new DescartarSugerenciaVisitaCorreoCommandHandler(
                new SugerenciaVisitaCorreoRepository(circuito), circuito, new ConversacionRepository(circuito),
                Alcance(circuito, gestora), gestora, circuito)
            .Handle(new DescartarSugerenciaVisitaCorreoCommand(_sugerencia.Id), default);

        resultado.EsExitoso.Should().Be(!pierdeElAlcance);
        if (pierdeElAlcance)
            resultado.Error.Codigo.Should().Be("SugerenciaVisitaCorreo.NoEncontrada", "responde como si no existiera");
        await using var contexto = CrearContexto();
        (await contexto.SugerenciasVisitaCorreo.SingleAsync()).Resuelta.Should().Be(!pierdeElAlcance);
    }

    /// <summary>La carrera entre decidir el acceso y guardar en otra tabla: la frena la versión de la Conversación.</summary>
    [Fact]
    public async Task Descartar_la_sugerencia_de_una_Conversacion_reasignada_en_el_propio_guardado_no_se_guarda()
    {
        await using var circuito = CrearContexto();
        var gestora = new Gestora(_gestora, _tenant);
        var reasignada = false;
        circuito.SavingChanges += (_, _) =>
        {
            if (reasignada)
                return;
            reasignada = true;
            ReasignarAsync(_clienteFueraDeCartera).GetAwaiter().GetResult();
        };

        var descartar = () => new DescartarSugerenciaVisitaCorreoCommandHandler(
                new SugerenciaVisitaCorreoRepository(circuito), circuito, new ConversacionRepository(circuito),
                Alcance(circuito, gestora), gestora, circuito)
            .Handle(new DescartarSugerenciaVisitaCorreoCommand(_sugerencia.Id), default);

        await descartar.Should().ThrowAsync<DbUpdateConcurrencyException>("ConcurrenciaBehavior la convierte en el conflicto de siempre");
        reasignada.Should().BeTrue("control: el cambio ajeno ocurre al guardar");
        await using var contexto = CrearContexto();
        (await contexto.SugerenciasVisitaCorreo.SingleAsync()).Resuelta.Should().BeFalse();
    }

    private Task AplicarAsync(Cambio cambio) => cambio switch
    {
        Cambio.ReasignadaFueraDeCartera => ReasignarAsync(_clienteFueraDeCartera),
        Cambio.ReasignadaAOtroVisible => ReasignarAsync(_otroClienteVisible),
        _ => VincularALaDeDestinoAsync(),
    };

    private Task PerderAsync(Perdida perdida) => perdida switch
    {
        Perdida.ReasignadaFueraDeCartera => ReasignarAsync(_clienteFueraDeCartera),
        Perdida.CarteraRevocada => RevocarCarteraAsync(_otroClienteVisible),
        _ => EliminarConversacionAsync(),
    };

    private async Task ConcederCarteraAsync(Empresa clienteEmpresarial)
    {
        await using var otro = CrearContexto();
        otro.AddRange(Cartera(clienteEmpresarial));
        await otro.SaveChangesAsync();
    }

    private async Task RevocarCarteraAsync(Empresa clienteEmpresarial)
    {
        var carteraId = _carteraPorCliente[clienteEmpresarial.Id];
        await using var otro = CrearContexto();
        (await otro.AsignacionesCartera.SingleAsync(c => c.Id == carteraId)).Cerrar(MotivoCierreAsignacion.Revocada, DateTime.UtcNow);
        await otro.SaveChangesAsync();
    }

    private async Task EliminarConversacionAsync()
    {
        await using var otro = CrearContexto();
        await otro.Conversaciones.Where(c => c.Id == _conversacion.Id).ExecuteDeleteAsync();
    }

    private AlcanceDatosService Alcance(CaeManagerDbContext circuito, Gestora gestora) =>
        new(circuito, gestora, new TenantActualAmbiental { TenantId = _tenant }, new SesionPrivilegiadaAusente());

    /// <summary>El alta que se espera que cree la Visita. Ver <see cref="IntentarAsync"/>.</summary>
    private async Task<Guid> CrearVisitaAsync(
        CaeManagerDbContext circuito, bool asignando = false, Func<Task>? trasDeshacerElPrimerIntento = null,
        CancellationToken cancellationToken = default)
    {
        var resultado = await IntentarAsync(
            circuito, asignando: asignando, trasDeshacerElPrimerIntento: trasDeshacerElPrimerIntento, cancellationToken: cancellationToken);

        resultado.EsExitoso.Should().BeTrue(resultado.EsFallido ? resultado.Error.Codigo : "");
        await using var comprobacion = CrearContexto();
        (await comprobacion.Visitas.CountAsync()).Should().Be(1, "una por petición");
        return resultado.Valor;
    }

    /// <summary>Envía el Command como el circuito: si falla, se restauran los cambios del contexto (<see cref="RestauracionCambiosDeComandoBehavior{TRequest,TResponse}"/>).</summary>
    /// <param name="circuito">El contexto del circuito, con lo que ya tenga cargado.</param>
    /// <param name="alCargarLaSugerencia">Lo que hace otra persona con la Conversación ya autorizada y la sugerencia sin resolver.</param>
    /// <param name="asignando">Con <c>AsignarYCrearGestiones</c>, como la pantalla.</param>
    /// <param name="trasDeshacerElPrimerIntento">Asignando, el primer intento se deshace en la base y, tras esto, se repite.</param>
    /// <param name="cancellationToken">El de la petición.</param>
    /// <param name="sinSuConversacion">La pantalla ya dijo que el Centro no es del Cliente empresarial de la conversación.</param>
    private async Task<Result<Guid>> IntentarAsync(
        CaeManagerDbContext circuito, Func<Task>? alCargarLaSugerencia = null, bool asignando = false,
        Func<Task>? trasDeshacerElPrimerIntento = null, CancellationToken cancellationToken = default, bool sinSuConversacion = false)
    {
        var gestora = new Gestora(_gestora, _tenant);
        var alcance = Alcance(circuito, gestora);
        var paquete = new PaqueteDocumentalVisitaService(
            circuito, circuito, circuito, circuito, circuito, circuito, circuito, new ConversacionRepository(circuito),
            _almacenamiento, _accesos, alcance, new MemoriasDeAutorizacion(alcance, [], gestora, new CriterioConOutbound()),
            circuito, circuito, circuito, new TransaccionDeComando(circuito), new RegistroDeAvisos<PaqueteDocumentalVisitaService>(_avisos));
        var handler = new CrearVisitaCommandHandler(
            new VisitaRepository(circuito), new VisitaTrabajadorRepository(circuito), circuito, circuito, circuito,
            new SugerenciasConGancho(new SugerenciaVisitaCorreoRepository(circuito), alCargarLaSugerencia), circuito,
            new PaqueteConGancho(paquete, _trasDecidirElEvento), Doble.De<IEvaluadorExpedienteVisitaService>(),
            gestora, new PublicadorDelTimeline(circuito, _avisos, _pendienteAlPublicar, _alPublicar), circuito,
            new RegistroDeAvisos<CrearVisitaCommandHandler>(_avisos), alcance, new ConversacionRepository(circuito), circuito,
            altaConAsignaciones: new AltaDeVisitaConAsignaciones(
                Doble.De<IPlanAltaVisitaService>(PlanConUnaAsignacionYUnaGestion()),
                Doble.De<IAutoridadAsignacionesService>((IReadOnlyList<Guid>)[_trabajador.Id]),
                new AsignacionRepository(circuito), new GestionRepository(circuito), Doble.De<IAltaAcreditacionesPlataformaService>(),
                new SerializacionSinCandado(circuito, trasDeshacerElPrimerIntento), alcance, circuito, new VisitaRepository(circuito)));

        using var instantanea = ((IRestauracionCambiosDeComando)circuito).CapturarRestauracion();
        var resultado = await handler.Handle(
            new CrearVisitaCommand(
                _centro.Id, Hoy.AddDays(1), Hoy.AddDays(2), [_trabajador.Id], null, _sugerencia.Id, AsignarYCrearGestiones: asignando,
                SinSuConversacion: sinSuConversacion),
            cancellationToken);
        if (resultado.EsFallido)
            instantanea.Restaurar();
        return resultado;
    }

    /// <summary>El Trabajador no está asignado al Centro y le falta un documento.</summary>
    private PlanAltaVisitaDto PlanConUnaAsignacionYUnaGestion() => new(
        [new AsignacionPrevistaDto(_trabajador.Id, "Ana Prueba")],
        [new GestionPrevistaDto(_trabajador.Id, "Ana Prueba", Guid.NewGuid(), "Reconocimiento", MotivoGestionPrevista.Falta)],
        Solapadas: []);

    /// <summary>
    /// El intento falló por <paramref name="motivo"/> (null si la comprobación no lo dio) y no ha creado nada, ni en la base ni en el contexto del circuito: otro
    /// guardado suyo tampoco escribe nada. Deja <see cref="_avisos"/> vacío para el intento siguiente.
    /// </summary>
    private async Task ComprobarNadaCreadoAsync(CaeManagerDbContext circuito, Result<Guid> resultado, string? motivo)
    {
        resultado.EsFallido.Should().BeTrue("con lo guardado ya no se decide lo mismo que con lo cargado");
        resultado.Error.Codigo.Should().Be("Visita.ConversacionCambiada");
        resultado.Error.Mensaje.Should().StartWith(
            "No se ha creado la visita porque no hemos podido confirmar su conversación. Revisa los datos y vuelve a guardar.");
        await ComprobarNadaGuardadoAsync(circuito, motivo);
    }

    private async Task ComprobarNadaGuardadoAsync(CaeManagerDbContext circuito, string? motivo)
    {
        circuito.ChangeTracker.Entries().Where(e => e.State != EntityState.Unchanged).Should().BeEmpty();
        (await circuito.SaveChangesAsync()).Should().Be(0, "otro guardado del circuito no escribe nada del alta rechazada");

        await using var contexto = CrearContexto();
        using (new AssertionScope())
        {
            (await contexto.Visitas.CountAsync()).Should().Be(0);
            (await contexto.VisitasTrabajadores.CountAsync()).Should().Be(0);
            (await contexto.Asignaciones.CountAsync()).Should().Be(0);
            (await contexto.Gestiones.CountAsync()).Should().Be(0);
            (await contexto.SugerenciasVisitaCorreo.SingleAsync()).Resuelta.Should().BeFalse("sigue pendiente");
            (await contexto.Mensajes.CountAsync(m => m.Direccion == DireccionMensaje.Saliente)).Should().Be(0);
            (await contexto.EventosConversacion.CountAsync(e => e.Tipo == TipoEventoConversacion.VisitaCreada)).Should().Be(0);
            _accesos.Registrados.Should().BeEmpty("sin armar el paquete no se accede a ningún documento sensible");
            _almacenamiento.ZipsGuardados.Should().Be(0);
            if (motivo is null)
                _avisos.Should().BeEmpty();
            else
                _avisos.Should().ContainSingle().Which.Should().Contain(motivo).And.NotContain("Demo").And.NotContain("@");
        }
        _avisos.Clear();
    }

    /// <summary>
    /// La conversación quedó en otro Cliente empresarial que quien crea la Visita también alcanza, pero el Centro no es suyo: no se crea
    /// nada sin decirlo y, dicho, se crea una sola Visita que resuelve la sugerencia y no deja nada en la conversación.
    /// </summary>
    private async Task ComprobarQueSoloSeCreaSinSuConversacionAsync(CaeManagerDbContext circuito, bool asignando)
    {
        var sinDecirlo = await IntentarAsync(circuito, asignando: asignando);
        sinDecirlo.Error.Codigo.Should().Be(CrearVisitaCommandHandler.CodigoCentroDeOtroCliente);
        await ComprobarNadaGuardadoAsync(circuito, motivo: null);

        var resultado = await IntentarAsync(circuito, asignando: asignando, sinSuConversacion: true);
        resultado.EsExitoso.Should().BeTrue(resultado.EsFallido ? resultado.Error.Codigo : "");

        await using var contexto = CrearContexto();
        using var _ = new AssertionScope();
        (await contexto.SugerenciasVisitaCorreo.SingleAsync()).Resuelta.Should().BeTrue();
        (await contexto.Visitas.SingleAsync()).ConversacionOrigenId.Should().BeNull();
        (await contexto.Mensajes.CountAsync(m => m.Direccion == DireccionMensaje.Saliente)).Should().Be(0);
        (await contexto.EventosConversacion.CountAsync(e => e.Tipo == TipoEventoConversacion.VisitaCreada)).Should().Be(0);
        await ComprobarAsignacionYGestionAsync(asignando, mensajeOrigenId: null);
    }

    /// <summary>Asignando, una Asignación y una Gestión, enlazada al mensaje solo si la Visita resolvió la sugerencia; si no, ninguna.</summary>
    private async Task ComprobarAsignacionYGestionAsync(bool asignando, Guid? mensajeOrigenId)
    {
        await using var contexto = CrearContexto();
        (await contexto.Asignaciones.CountAsync()).Should().Be(asignando ? 1 : 0);
        (await contexto.Gestiones.Select(g => g.MensajeOrigenId).ToListAsync()).Should().Equal(asignando ? [mensajeOrigenId] : Array.Empty<Guid?>());
    }

    /// <summary>La sugerencia, el paquete y el evento de la Visita del último intento quedan en <paramref name="conversacionId"/>, y solo ahí.</summary>
    private async Task ComprobarResueltaEnAsync(Guid conversacionId, Guid visitaId)
    {
        await using var contexto = CrearContexto();
        using var _ = new AssertionScope();
        (await contexto.SugerenciasVisitaCorreo.SingleAsync()).Resuelta.Should().BeTrue();
        (await contexto.Visitas.SingleAsync(v => v.Id == visitaId)).ConversacionOrigenId.Should().Be(conversacionId);
        (await contexto.Mensajes.Where(m => m.Direccion == DireccionMensaje.Saliente).Select(m => m.ConversacionId).ToListAsync())
            .Should().Equal(conversacionId);
        var eventos = await contexto.EventosConversacion.Where(e => e.Tipo == TipoEventoConversacion.VisitaCreada).ToListAsync();
        eventos.Select(e => (e.ConversacionId, e.ReferenciaId)).Should().Equal((conversacionId, visitaId));
        _avisos.Should().BeEmpty();
    }

    private async Task ComprobarPaqueteAdjuntoAsync(int entrantes)
    {
        var guardada = await LeerConversacionAsync();
        using var _ = new AssertionScope();
        await ComprobarSugerenciaYEventoAsync(sugerenciaResuelta: true, conEvento: true);
        _avisos.Should().BeEmpty();
        _almacenamiento.Zips.Should().ContainSingle();
        _accesos.Registrados.Should().ContainSingle("control: armar el paquete sí registra el acceso");
        guardada.Mensajes.Count(m => m.Direccion == DireccionMensaje.Entrante).Should().Be(entrantes, "lo que guardó el otro se conserva");
        guardada.Mensajes.Should().ContainSingle(m => m.Direccion == DireccionMensaje.Saliente, "el paquete sale una sola vez")
            .Which.Adjuntos.Should().ContainSingle("la Visita nace con su paquete documental").Which.TipoContenido.Should().Be("application/zip");
    }

    private async Task ComprobarSinPaqueteAsync(string motivo, bool sugerenciaResuelta = true, bool conEvento = false)
    {
        await using var contexto = CrearContexto();
        using var _ = new AssertionScope();
        await ComprobarSugerenciaYEventoAsync(sugerenciaResuelta, conEvento);
        (await contexto.Mensajes.CountAsync(m => m.Direccion == DireccionMensaje.Saliente)).Should().Be(0, "no sale en ninguna Conversación");
        (await contexto.Set<AdjuntoMensaje>().CountAsync()).Should().Be(0);
        _almacenamiento.Zips.Should().BeEmpty("un zip que no se adjunta no queda huérfano en el almacén");
        _avisos.Should().ContainSingle(a => a.Contains("paquete documental")).Which.Should().Contain(motivo);
        _avisos.Should().HaveCount(sugerenciaResuelta && !conEvento ? 2 : 1, "que falte el evento de una sugerencia resuelta también consta");
        _avisos.Should().OnlyContain(
            a => !a.Contains('@') && !a.Contains("Demo") && !a.Contains("clave/"), "el aviso no lleva datos personales ni la clave del fichero");
    }

    /// <summary>La Visita solo nace enlazada a la Conversación si resolvió la sugerencia.</summary>
    private async Task ComprobarSugerenciaYEventoAsync(bool sugerenciaResuelta, bool conEvento)
    {
        await using var contexto = CrearContexto();
        var sugerencia = await contexto.SugerenciasVisitaCorreo.SingleAsync();
        sugerencia.Resuelta.Should().Be(sugerenciaResuelta);
        var visita = await contexto.Visitas.SingleAsync();
        visita.ConversacionOrigenId.Should().Be(sugerenciaResuelta ? _conversacion.Id : null);
        visita.Origen.Should().Be(sugerenciaResuelta ? OrigenVisita.Correo : OrigenVisita.Manual);
        var eventos = await contexto.EventosConversacion.Where(e => e.Tipo == TipoEventoConversacion.VisitaCreada).ToListAsync();
        eventos.Select(e => (e.ConversacionId, e.ReferenciaId)).Should().Equal(
            conEvento ? [(_conversacion.Id, visita.Id)] : Array.Empty<(Guid, Guid)>());
    }

    private async Task<Conversacion> LeerConversacionAsync()
    {
        await using var contexto = CrearContexto();
        return (await new ConversacionRepository(contexto).ObtenerPorIdAsync(_conversacion.Id))!;
    }

    /// <summary>Deja en la Conversación un Adjunto, un Participante y un cambio de estado guardados. Devuelve el Adjunto.</summary>
    private async Task<Guid> AnadirHijosAsync()
    {
        var adjuntoId = Guid.Empty;
        await CambiarConversacionAsync(c =>
        {
            adjuntoId = c.Mensajes.Single().AgregarAdjunto("formacion.pdf", "application/pdf", 10, "clave/entrante").Id;
            c.AgregarParticipante("coordinacion@ejemplo.test", RolParticipante.Para, TipoParticipanteOrigen.Desconocido);
            c.CambiarEstado(EstadoConversacion.Cerrada).EsExitoso.Should().BeTrue();
            c.CambiarEstado(EstadoConversacion.Abierta).EsExitoso.Should().BeTrue();
        });
        return adjuntoId;
    }

    private Task EntraOtroCorreoAsync() => EntraOtroCorreoAsync(DateTime.UtcNow);

    private Task EntraOtroCorreoAsync(DateTime fechaUtc) => CambiarConversacionAsync(c =>
        c.AgregarMensaje(DireccionMensaje.Entrante, c.Canal, "coordinacion@ejemplo.test", "<p>Otro</p>", fechaUtc));

    private Task ReasignarAsync(Empresa clienteEmpresarial) => CambiarConversacionAsync(c => c.AsignarCliente(clienteEmpresarial.Id));

    /// <summary>Otra persona, o la ingesta, guarda un cambio en la Conversación desde su propio contexto.</summary>
    private async Task CambiarConversacionAsync(Action<Conversacion> cambio)
    {
        await using var otro = CrearContexto();
        cambio((await new ConversacionRepository(otro).ObtenerPorIdAsync(_conversacion.Id))!);
        await otro.SaveChangesAsync();
    }

    /// <summary>Lo que guarda <c>VincularConversacionCommand</c>, que solo admite WhatsApp como origen.</summary>
    private Task VincularALaDeDestinoAsync() => VincularAsync(_conversacion.Id, _conversacionDeDestino.Id);

    private async Task VincularAsync(Guid origenId, Guid destinoId)
    {
        await using var otro = CrearContexto();
        var repositorio = new ConversacionRepository(otro);
        var origen = (await repositorio.ObtenerPorIdAsync(origenId))!;
        var destino = (await repositorio.ObtenerPorIdAsync(destinoId))!;
        if (origen.Estado != EstadoConversacion.Cerrada)
            origen.CambiarEstado(EstadoConversacion.Cerrada).EsExitoso.Should().BeTrue();
        destino.AbsorberMensajesDe(origen);
        otro.Add(new EventoConversacion(destino.Id, TipoEventoConversacion.ConversacionVinculada, origen.Id, DateTime.UtcNow));
        await otro.SaveChangesAsync();
    }

    private async Task VincularReabrirYRecibirAsync()
    {
        await VincularALaDeDestinoAsync();
        await CambiarConversacionAsync(c => c.CambiarEstado(EstadoConversacion.Abierta).EsExitoso.Should().BeTrue());
        await EntraOtroCorreoAsync();
    }

    private CaeManagerDbContext CrearContexto(params IInterceptor[] ademas)
    {
        var tenant = new TenantActualAmbiental { TenantId = _tenant };
        return new CaeManagerDbContext(
            new DbContextOptionsBuilder<CaeManagerDbContext>().UseSqlite(_conexion)
                .AddInterceptors([new TenantSelladoInterceptor(tenant), new ConcurrenciaOptimistaInterceptor(), .. ademas]).Options,
            new EphemeralDataProtectionProvider(), tenant);
    }

    /// <summary>
    /// Ejecuta la acción justo antes de los primeros guardados del circuito que insertan un <typeparamref name="T"/>: con
    /// <see cref="Mensaje"/>, los del paquete; con <see cref="Visita"/>, el del alta.
    /// </summary>
    private sealed class AntesDeGuardar<T>(Func<Task> accion, int veces = 1) : SaveChangesInterceptor where T : class
    {
        private int _hechas;

        public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (_hechas < veces && eventData.Context!.ChangeTracker.Entries<T>().Any(e => e.State == EntityState.Added))
            {
                _hechas++;
                await accion();
            }
            return result;
        }
    }

    /// <summary>Ejecuta la acción una vez, justo después del guardado del circuito que inserta un <typeparamref name="T"/>.</summary>
    private sealed class TrasGuardar<T>(Func<Task> accion) : SaveChangesInterceptor where T : class
    {
        private bool _insertando;
        private bool _hecha;

        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            _insertando = eventData.Context!.ChangeTracker.Entries<T>().Any(e => e.State == EntityState.Added);
            return ValueTask.FromResult(result);
        }

        public override async ValueTask<int> SavedChangesAsync(
            SaveChangesCompletedEventData eventData, int result, CancellationToken cancellationToken = default)
        {
            if (_insertando && !_hecha)
            {
                _hecha = true;
                await accion();
            }
            return result;
        }
    }

    /// <summary>El repositorio real; la acción ocurre al cargar la sugerencia, ya autorizada su Conversación y sin resolverla aún.</summary>
    private sealed class SugerenciasConGancho(ISugerenciaVisitaCorreoRepository real, Func<Task>? alCargar) : ISugerenciaVisitaCorreoRepository
    {
        public async Task<SugerenciaVisitaCorreo?> ObtenerPorIdAsync(Guid id, CancellationToken cancellationToken = default)
        {
            var sugerencia = await real.ObtenerPorIdAsync(id, cancellationToken);
            if (alCargar is not null)
                await alCargar();
            return sugerencia;
        }

        public Task<bool> ExisteDelMensajeAsync(Guid mensajeId, CancellationToken cancellationToken = default) =>
            real.ExisteDelMensajeAsync(mensajeId, cancellationToken);

        public void Agregar(SugerenciaVisitaCorreo sugerencia) => real.Agregar(sugerencia);
    }

    /// <summary>El servicio real; la acción ocurre tras la decisión que sigue a adjuntar el paquete, que es la del evento.</summary>
    private sealed class PaqueteConGancho(IPaqueteDocumentalVisitaService real, Func<Task>? trasDecidirElEvento) : IPaqueteDocumentalVisitaService
    {
        private bool _enviado;

        public async Task GenerarYEnviarAsync(Guid visitaId, DestinoPaqueteVisita destino, CancellationToken cancellationToken = default)
        {
            await real.GenerarYEnviarAsync(visitaId, destino, cancellationToken);
            _enviado = true;
        }

        public async Task<string?> MotivoParaNoUsarDestinoAsync(DestinoPaqueteVisita destino, CancellationToken cancellationToken = default)
        {
            var motivo = await real.MotivoParaNoUsarDestinoAsync(destino, cancellationToken);
            if (_enviado && trasDecidirElEvento is not null)
                await trasDecidirElEvento();
            return motivo;
        }

        public Task<PaqueteDocumentalZip?> ConstruirAsync(Guid visitaId, bool conIndiceDeNoIncluidos = false,
            Func<CaeManager.Application.Documentos.PaqueteDocumental.RevisionFirmas, Task<bool>>? confirmarFirmasAsync = null, CancellationToken cancellationToken = default) =>
            real.ConstruirAsync(visitaId, conIndiceDeNoIncluidos, confirmarFirmasAsync, cancellationToken);

        public Task<LoQueNoViaja> LoQueNoViajaraAsync(Guid visitaId, CancellationToken cancellationToken = default) =>
            real.LoQueNoViajaraAsync(visitaId, cancellationToken);
    }

    private sealed class AlmacenamientoEnMemoria : IFileStorageService
    {
        public Func<Task>? AlAbrir { get; set; }

        /// <summary>Lo único que guarda el alta es el zip del paquete.</summary>
        public HashSet<string> Zips { get; } = [];

        public int ZipsGuardados { get; private set; }

        public Task<string> GuardarAsync(Stream contenido, string nombreArchivoOriginal, CancellationToken cancellationToken = default)
        {
            var clave = $"clave/{++ZipsGuardados}-{nombreArchivoOriginal}";
            Zips.Add(clave);
            return Task.FromResult(clave);
        }

        public async Task<Stream> AbrirAsync(string identificador, CancellationToken cancellationToken = default)
        {
            if (AlAbrir is not null)
                await AlAbrir();
            return new MemoryStream(Encoding.UTF8.GetBytes("contenido"));
        }

        public Task EliminarAsync(string identificador, CancellationToken cancellationToken = default)
        {
            Zips.Remove(identificador);
            return Task.CompletedTask;
        }
    }

    /// <summary>Anota cada documento del que se pide registrar el acceso; si es sensible lo decide el servicio real.</summary>
    private sealed class RegistroDeAccesos : IRegistroAccesoDocumentoSensibleService
    {
        public List<Guid> Registrados { get; } = [];

        public Task RegistrarSiSensibleAsync(
            Guid documentoId, TipoAccesoDocumentoSensible tipoAcceso, CancellationToken cancellationToken = default)
        {
            Registrados.Add(documentoId);
            return Task.CompletedTask;
        }

        public Task RegistrarSiSensibleAsync(
            Guid recursoId, Guid tipoDocumentoId, TipoAccesoDocumentoSensible tipoAcceso, CancellationToken cancellationToken = default) =>
            RegistrarSiSensibleAsync(recursoId, tipoAcceso, cancellationToken);
    }

    /// <summary>Gestora CAE en su Tenant de origen: solo alcanza lo que le da su Asignación de Cartera.</summary>
    private sealed class Gestora(Guid id, Guid tenant) : ICurrentUserService
    {
        public Task<Guid?> ObtenerUsuarioActualIdAsync() => Task.FromResult<Guid?>(id);
        public Task<string?> ObtenerRolEfectivoAsync() => Task.FromResult<string?>("GestorCae");
        public Task<string?> ObtenerRolOrigenAsync() => ObtenerRolEfectivoAsync();
        public Task<Guid?> ObtenerTenantOrigenIdAsync() => Task.FromResult<Guid?>(tenant);
        public Task<bool> TieneDobleFactorActivoAsync() => Task.FromResult(true);
        public Task<PapelActivo> ObtenerPapelActivoAsync() => Task.FromResult(PapelActivo.TenantDeOrigen);
    }

    private sealed class CriterioConOutbound : ICriterioDeOutbound
    {
        public Task<bool> AdmiteOutboundAsync(PapelActivo papel, CancellationToken cancellationToken = default) => Task.FromResult(true);

        public Task<bool> CierraPorSoloInboundAsync(PapelActivo papel, CancellationToken cancellationToken = default) => Task.FromResult(false);
    }

    /// <summary>Entrega el evento al manejador real, que lo escribe en el timeline con el contexto del circuito.</summary>
    private sealed class PublicadorDelTimeline(
        CaeManagerDbContext circuito, List<string> avisos, List<bool> pendiente, Func<Task>? alPublicar) : IPublisher
    {
        public async Task Publish(object notification, CancellationToken cancellationToken = default)
        {
            pendiente.Add(circuito.ChangeTracker.HasChanges());
            if (alPublicar is not null)
                await alPublicar();
            await new RegistrarEventoVisitaCreadaHandler(
                new ConversacionRepository(circuito), new EventoConversacionRepository(circuito), circuito, new RegistroDeAvisos<RegistrarEventoVisitaCreadaHandler>(avisos), circuito)
                .Handle((VisitaCreadaEvent)notification, cancellationToken);
        }

        public Task Publish<TNotification>(TNotification notification, CancellationToken cancellationToken = default)
            where TNotification : INotification => Publish((object)notification, cancellationToken);
    }

    /// <summary>
    /// La operación del alta sin el candado, que es de PostgreSQL. Con <paramref name="trasDeshacer"/>, el primer intento se
    /// escribe y se deshace en la base, y se repite con el contexto vacío, como hace la real ante un error transitorio. Si la
    /// operación falla, vacía el contexto, también como la real (<see cref="TransaccionDeComando"/>).
    /// </summary>
    private sealed class SerializacionSinCandado(CaeManagerDbContext circuito, Func<Task>? trasDeshacer) : ISerializacionAltasAcreditacionEmpresa
    {
        public async Task<Result> EjecutarAsync(Func<CancellationToken, Task<Result>> operacion, CancellationToken cancellationToken = default)
        {
            if (trasDeshacer is not null)
            {
                await using (var transaccion = await circuito.Database.BeginTransactionAsync(cancellationToken))
                {
                    (await operacion(cancellationToken)).EsExitoso.Should().BeTrue("control: el primer intento llegó a escribir");
                    (await circuito.SugerenciasVisitaCorreo.SingleAsync(cancellationToken)).Resuelta.Should().BeTrue("control: y resolvió la sugerencia");
                    await transaccion.RollbackAsync(cancellationToken);
                }
                circuito.ChangeTracker.Clear();
                await trasDeshacer();
            }
            var resultado = await operacion(cancellationToken);
            if (resultado.EsFallido)
                circuito.ChangeTracker.Clear();
            return resultado;
        }
    }

    private sealed class RegistroDeAvisos<T>(List<string> avisos) : ILogger<T>
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (logLevel >= LogLevel.Warning)
                avisos.Add(formatter(state, exception));
        }
    }
}
