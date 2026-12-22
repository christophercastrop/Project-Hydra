using System.Data.Common;
using CaeManager.Application.Common;
using CaeManager.Application.Comunicaciones.Commands.AsignarClienteConversacion;
using CaeManager.Application.Comunicaciones.Matching;
using CaeManager.Application.Comunicaciones.Queries.ObtenerConversacionPorId;
using CaeManager.Application.Documentos;
using CaeManager.Domain.Comunicaciones;
using CaeManager.Infrastructure.MultiTenancy;
using CaeManager.Infrastructure.Persistence;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Xunit;
using Doble = CaeManager.Web.Tests.LecturasTrasUnCambioDeOtroCircuitoTests.Doble;

namespace CaeManager.Web.Tests;

/// <summary>
/// Asignar el Cliente empresarial enseña el hilo entero a otra Asignación de Cartera: vale solo para los mensajes que se vieron.
/// El circuito no tiene rastreada la conversación, porque el detalle es una proyección: sin la versión vista, la carga del
/// Command lee la de ahora y no hay copia antigua con la que chocar.
/// </summary>
public class AsignarClienteConVersionVistaTests : HiloReasignadoEnOtroCircuito
{
    private IAlcanceDatosService SinTriaje => Doble.De<IAlcanceDatosService>((IReadOnlyList<Guid>)new[] { _clienteEmpresarialEnCartera }, false);

    [Fact]
    public async Task Un_mensaje_que_entra_despues_de_leer_el_detalle_rechaza_la_asignacion()
    {
        var id = await SembrarSinClienteEmpresarialAsync();
        await using var circuito = CrearContexto(_tenant);
        var visto = await LeerDetalleAsync(circuito, id);
        await RecibirMensajeAsync(id);

        var resultado = await AsignarAsync(circuito, id, visto.Version);

        resultado.EsFallido.Should().BeTrue();
        resultado.Error.Codigo.Should().Be(ConcurrenciaOptimista.CodigoConflicto);
        (await GuardadaAsync(id)).ClienteId.Should().BeNull();

        // Tras volver a leer, la decisión ya incluye el mensaje y prospera en el mismo circuito.
        var releido = await LeerDetalleAsync(circuito, id);
        releido.Mensajes.Should().HaveCount(2);
        (await AsignarAsync(circuito, id, releido.Version)).EsExitoso.Should().BeTrue();
        (await GuardadaAsync(id)).ClienteId.Should().Be(_clienteEmpresarialEnCartera);
    }

    [Fact]
    public async Task Sin_cambios_desde_que_se_leyo_el_detalle_la_asignacion_prospera()
    {
        var id = await SembrarSinClienteEmpresarialAsync();
        await using var circuito = CrearContexto(_tenant);
        var visto = await LeerDetalleAsync(circuito, id);

        (await AsignarAsync(circuito, id, visto.Version)).EsExitoso.Should().BeTrue();

        (await GuardadaAsync(id)).ClienteId.Should().Be(_clienteEmpresarialEnCartera);
    }

    /// <summary>La versión se lee antes que los mensajes: el que entra entre las dos lecturas provoca el rechazo en vez de ocultarlo.</summary>
    [Fact]
    public async Task Un_mensaje_que_entra_mientras_se_lee_el_detalle_deja_la_version_anterior_y_la_asignacion_se_rechaza()
    {
        var id = await SembrarSinClienteEmpresarialAsync();
        var antes = (await GuardadaAsync(id)).Version;
        var llegada = new AntesDeLeerLosMensajes(() => RecibirMensajeAsync(id));
        await using var circuito = CrearContexto(new TenantActualAmbiental { TenantId = _tenant }, [llegada], []);

        var visto = await LeerDetalleAsync(circuito, id);

        llegada.Saltado.Should().BeTrue("el mensaje tiene que haber entrado entre las dos lecturas");
        visto.Mensajes.Should().HaveCount(2);
        visto.Version.Should().Be(antes);
        (await GuardadaAsync(id)).Version.Should().NotBe(antes);
        (await AsignarAsync(circuito, id, visto.Version)).Error.Codigo.Should().Be(ConcurrenciaOptimista.CodigoConflicto);
        (await GuardadaAsync(id)).ClienteId.Should().BeNull();
    }

    /// <summary>
    /// La fecha la pone el proveedor: un correo reintentado llega con una anterior y WhatsApp fecha por segundos, así que dos mensajes
    /// seguidos pueden traer la misma. Que no adelante la fecha del hilo no quiere decir que se haya visto.
    /// </summary>
    [Theory]
    [InlineData(CanalConversacion.Correo, -3600)]
    [InlineData(CanalConversacion.Correo, 0)]
    [InlineData(CanalConversacion.WhatsApp, -3600)]
    [InlineData(CanalConversacion.WhatsApp, 0)]
    public async Task Un_mensaje_atrasado_o_del_mismo_segundo_tambien_rechaza_la_asignacion(CanalConversacion canal, int segundos)
    {
        var id = await SembrarSinClienteEmpresarialAsync(canal);
        await using var circuito = CrearContexto(_tenant);
        var visto = await LeerDetalleAsync(circuito, id);
        var fechaDelHilo = (await GuardadaAsync(id)).FechaUltimoMensajeUtc;
        await RecibirMensajeAsync(id, canal, fechaDelHilo.AddSeconds(segundos));
        (await GuardadaAsync(id)).FechaUltimoMensajeUtc.Should().Be(fechaDelHilo, "la prueba necesita un mensaje que no adelante la fecha");

        var resultado = await AsignarAsync(circuito, id, visto.Version);

        resultado.EsFallido.Should().BeTrue();
        resultado.Error.Codigo.Should().Be(ConcurrenciaOptimista.CodigoConflicto);
        (await GuardadaAsync(id)).ClienteId.Should().BeNull();
    }

    /// <summary>El Command ya comparó la versión vista y todavía no ha guardado: responde el token.</summary>
    [Theory]
    [InlineData(CanalConversacion.Correo, 60)]
    [InlineData(CanalConversacion.Correo, -3600)]
    [InlineData(CanalConversacion.WhatsApp, 0)]
    public async Task Un_mensaje_que_entra_entre_la_comparacion_y_el_guardado_rechaza_la_asignacion(CanalConversacion canal, int segundos)
    {
        var id = await SembrarSinClienteEmpresarialAsync(canal);
        var guardada = await GuardadaAsync(id);
        var llegada = new AntesDeGuardar(() => RecibirMensajeAsync(id, canal, guardada.FechaUltimoMensajeUtc.AddSeconds(segundos)));
        await using var circuito = CrearContexto(new TenantActualAmbiental { TenantId = _tenant }, [llegada], []);

        var resultado = await AsignarAsync(circuito, id, guardada.Version);

        llegada.Saltado.Should().BeTrue("el mensaje tiene que haber entrado después de comparar");
        resultado.EsFallido.Should().BeTrue();
        resultado.Error.Codigo.Should().Be(ConcurrenciaOptimista.CodigoConflicto);
        (await GuardadaAsync(id)).ClienteId.Should().BeNull();
    }

    /// <summary>
    /// El circuito puede tener rastreada la conversación desde antes, por otra acción. Lo que cuenta es lo que se veía: con la
    /// versión de ahora la asignación prospera, y con la de la copia antigua choca.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Con_una_copia_antigua_en_el_circuito_decide_la_version_vista(bool vistaLaDeAhora)
    {
        var id = await SembrarSinClienteEmpresarialAsync();
        await using var circuito = CrearContexto(_tenant);
        var copia = (await circuito.Conversaciones.SingleAsync(c => c.Id == id)).Version;
        await RecibirMensajeAsync(id);
        var visto = await LeerDetalleAsync(circuito, id);
        visto.Version.Should().NotBe(copia);

        var resultado = await AsignarAsync(circuito, id, vistaLaDeAhora ? visto.Version : copia);

        resultado.EsExitoso.Should().Be(vistaLaDeAhora);
        if (!vistaLaDeAhora) resultado.Error.Codigo.Should().Be(ConcurrenciaOptimista.CodigoConflicto);
        (await GuardadaAsync(id)).ClienteId.Should().Be(vistaLaDeAhora ? _clienteEmpresarialEnCartera : null);
    }

    /// <summary>La versión no es autoridad: quien no alcanza la conversación no la asigna aunque acierte con la versión guardada.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Con_la_version_guardada_pero_fuera_de_la_cartera_responde_como_si_no_existiera(bool conOtroCliente)
    {
        var otro = conOtroCliente ? Guid.NewGuid() : (Guid?)null;
        var id = await SembrarAsync(otro);
        await using var circuito = CrearContexto(_tenant);

        var resultado = await AsignarAsync(circuito, id, (await GuardadaAsync(id)).Version, SinTriaje);

        resultado.EsFallido.Should().BeTrue();
        resultado.Error.Codigo.Should().Be("Conversacion.NoEncontrada");
        (await GuardadaAsync(id)).ClienteId.Should().Be(otro);
    }

    private Task<Domain.Common.Result> AsignarAsync(CaeManagerDbContext circuito, Guid id, Guid version, IAlcanceDatosService? alcance = null) =>
        EscriturasTrasReasignarElHiloEnOtroCircuitoTests.EnviarAsync(
            new AsignarClienteConversacionCommand(id, _clienteEmpresarialEnCartera, version), circuito, alcance ?? Cartera);

    private Task<Guid> SembrarSinClienteEmpresarialAsync(CanalConversacion canal = CanalConversacion.Correo) => SembrarAsync(null, canal);

    private async Task<Guid> SembrarAsync(Guid? clienteEmpresarialId, CanalConversacion canal = CanalConversacion.Correo)
    {
        await using var siembra = CrearContexto(_tenant);
        var conversacion = canal == CanalConversacion.WhatsApp
            ? Conversacion.CrearWhatsApp("+34600111222", Guid.NewGuid(), clienteEmpresarialId, null)
            : new Conversacion("Sin identificar", clienteEmpresarialId);
        conversacion.AgregarMensaje(DireccionMensaje.Entrante, canal, "contacto@ejemplo.es", "Primero", DateTime.UtcNow.AddMinutes(1));
        siembra.Add(conversacion);
        await siembra.SaveChangesAsync();
        return conversacion.Id;
    }

    /// <summary>Otra vía (la ingesta) guarda un mensaje en el mismo hilo; sin fecha, un correo posterior.</summary>
    private async Task RecibirMensajeAsync(Guid id, CanalConversacion canal = CanalConversacion.Correo, DateTime? fechaUtc = null)
    {
        await using var ingesta = CrearContexto(_tenant);
        (await ingesta.Conversaciones.SingleAsync(c => c.Id == id)).AgregarMensaje(
            DireccionMensaje.Entrante, canal, "contacto@otro.ejemplo.es", "Segundo", fechaUtc ?? DateTime.UtcNow.AddMinutes(5));
        await ingesta.SaveChangesAsync();
    }

    private async Task<Conversacion> GuardadaAsync(Guid id)
    {
        await using var contexto = CrearContexto(_tenant);
        return await contexto.Conversaciones.AsNoTracking().SingleAsync(c => c.Id == id);
    }

    private async Task<ConversacionDetalleDto> LeerDetalleAsync(CaeManagerDbContext circuito, Guid id)
    {
        // Las tablas que lee el detalle y no crea la base, que son solo las de los Commands.
        await using (var contexto = CrearContexto(_tenant))
        {
            var guion = contexto.Database.GenerateCreateScript();
            foreach (var tabla in new[] { "SugerenciasVisitaCorreo", "TiposDocumento", "ClasificacionesRelevanciaCae" })
            {
                var inicio = guion.IndexOf($"CREATE TABLE \"{tabla}\"", StringComparison.Ordinal);
                inicio.Should().BeGreaterThanOrEqualTo(0, $"el guion generado debe incluir la tabla {tabla}");
                await using var orden = contexto.Database.GetDbConnection().CreateCommand();
                orden.CommandText = guion[inicio..(guion.IndexOf("\n);", inicio, StringComparison.Ordinal) + 3)]
                    .Replace("CREATE TABLE", "CREATE TABLE IF NOT EXISTS");
                await orden.ExecuteNonQueryAsync();
            }
        }

        var detalle = await new ObtenerConversacionPorIdQueryHandler(
                circuito, circuito, circuito, circuito, circuito,
                Doble.De<ILectorDocumentosLegibles>((IReadOnlyList<ResumenDocumentoLegible>)[]), circuito, circuito,
                Cartera, new SinSanear(), Doble.De<IMotorCoincidenciaConversacionesService>(), Doble.De<IPoliticaNotaInterna>())
            .Handle(new ObtenerConversacionPorIdQuery(id), CancellationToken.None);
        detalle.Should().NotBeNull();
        return detalle!;
    }

    private sealed class SinSanear : ISanitizadorHtmlService
    {
        public string Sanear(string? html) => html ?? string.Empty;
    }

    /// <summary>Ejecuta algo una vez, cuando el Command ya decidió y va a guardar.</summary>
    private sealed class AntesDeGuardar(Func<Task> hacer) : SaveChangesInterceptor
    {
        public bool Saltado { get; private set; }

        public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (!Saltado)
            {
                Saltado = true;
                await hacer();
            }

            return result;
        }
    }

    /// <summary>Ejecuta algo una vez, justo antes de la consulta de los mensajes del hilo.</summary>
    private sealed class AntesDeLeerLosMensajes(Func<Task> hacer) : DbCommandInterceptor
    {
        public bool Saltado { get; private set; }

        public override async ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            if (!Saltado && command.CommandText.Contains("FROM \"Mensajes\"", StringComparison.Ordinal))
            {
                Saltado = true;
                await hacer();
            }

            return result;
        }
    }
}