using System.Data.Common;
using System.Reflection;
using CaeManager.Application.Common;
using CaeManager.Application.Comunicaciones;
using CaeManager.Application.Comunicaciones.Commands.AsignarClienteConversacion;
using CaeManager.Application.Comunicaciones.Matching;
using CaeManager.Application.Comunicaciones.Queries.ObtenerConversacionPorId;
using CaeManager.Application.Documentos;
using CaeManager.Application.Plataforma;
using CaeManager.Domain.Common;
using CaeManager.Domain.Comunicaciones;
using CaeManager.Domain.Empresas;
using CaeManager.Domain.Integraciones;
using CaeManager.Domain.Operaciones;
using CaeManager.Infrastructure.Autorizacion;
using CaeManager.Infrastructure.MultiTenancy;
using CaeManager.Infrastructure.Persistence;
using FluentAssertions;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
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

        var visto = await LeerDetalleAsync(circuito, id, SinInstantanea.Crear());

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

    /// <summary>
    /// Dos circuitos asignan a la vez un WhatsApp cuyo teléfono aún no tiene contacto. EF inserta el contacto antes de comparar la
    /// versión de la conversación, así que al segundo lo para el índice único del teléfono. Si era la misma conversación, responde
    /// el conflicto; si era otra con el mismo teléfono, nada de lo que se vio ha cambiado y la asignación prospera.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Con_el_telefono_registrado_a_la_vez_solo_hay_conflicto_si_cambio_esta_conversacion(bool enLaMisma)
    {
        await CrearIndiceDelTelefonoAsync();
        var id = await SembrarSinClienteEmpresarialAsync(CanalConversacion.WhatsApp);
        var laOtra = enLaMisma ? id : await SembrarSinClienteEmpresarialAsync(CanalConversacion.WhatsApp);
        var otroCliente = Guid.NewGuid();
        var alcance = Doble.De<IAlcanceDatosService>((IReadOnlyList<Guid>)new[] { _clienteEmpresarialEnCartera, otroCliente });
        var version = (await GuardadaAsync(id)).Version;
        var versionDeLaOtra = (await GuardadaAsync(laOtra)).Version;
        var aLaVez = new AntesDeGuardar(async () =>
        {
            await using var otro = CrearContexto(_tenant);
            (await AsignarAsync(otro, laOtra, versionDeLaOtra, alcance, otroCliente)).EsExitoso.Should().BeTrue();
        });
        var choque = new UnicidadComoPostgreSql();
        await using var circuito = CrearContexto(new TenantActualAmbiental { TenantId = _tenant }, [aLaVez, choque], []);

        var resultado = await AsignarAsync(circuito, id, version, alcance);

        choque.Veces.Should().Be(1, "la prueba necesita que lo pare el índice y no la versión");
        resultado.EsExitoso.Should().Be(!enLaMisma);
        if (enLaMisma) resultado.Error.Codigo.Should().Be(ConcurrenciaOptimista.CodigoConflicto);
        var queda = enLaMisma ? otroCliente : _clienteEmpresarialEnCartera;
        (await GuardadaAsync(id)).ClienteId.Should().Be(queda);
        (await GuardadaAsync(laOtra)).ClienteId.Should().Be(otroCliente);
        circuito.ChangeTracker.HasChanges().Should().BeFalse("lo rechazado no puede esperar al siguiente guardado del circuito");
        await using var contexto = CrearContexto(_tenant);
        (await contexto.ContactosWhatsApp.AsNoTracking().ToListAsync()).Should().ContainSingle().Which.ClienteId.Should().Be(queda);
    }

    /// <summary>
    /// Con el servicio de alcance y la transacción reales, que son los que memoizan y descartan. Entre el choque del teléfono y el
    /// segundo intento se revoca la Asignación de Cartera: lo que se resolvió para el primero ya no autoriza.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Una_cartera_revocada_entre_los_dos_intentos_no_asigna(bool revocada)
    {
        await CrearIndiceDelTelefonoAsync();
        var id = await SembrarSinClienteEmpresarialAsync(CanalConversacion.WhatsApp);
        var laOtra = await SembrarSinClienteEmpresarialAsync(CanalConversacion.WhatsApp);
        var gestor = await SembrarGestorConCarteraAsync(id);
        var version = (await GuardadaAsync(id)).Version;
        var versionDeLaOtra = (await GuardadaAsync(laOtra)).Version;
        var otroCliente = Guid.NewGuid();
        var aLaVez = new AntesDeGuardar(async () =>
        {
            await using var otro = CrearContexto(_tenant);
            (await AsignarAsync(otro, laOtra, versionDeLaOtra,
                Doble.De<IAlcanceDatosService>((IReadOnlyList<Guid>)new[] { otroCliente }), otroCliente)).EsExitoso.Should().BeTrue();
            if (!revocada) return;
            (await otro.AsignacionesCartera.SingleAsync(a => a.UsuarioId == gestor)).Cerrar(MotivoCierreAsignacion.Revocada, DateTime.UtcNow);
            await otro.SaveChangesAsync();
        });
        var choque = new UnicidadComoPostgreSql();
        var tenant = new TenantActualAmbiental { TenantId = _tenant };
        await using var circuito = CrearContexto(tenant, [aLaVez, choque], []);
        var alcance = new AlcanceDatosService(circuito, new GestorCaeDelTenant(gestor, _tenant), tenant, new SesionPrivilegiadaAusente());

        var resultado = await AsignarAsync(circuito, id, version, alcance);

        choque.Veces.Should().Be(1, "la prueba necesita un segundo intento");
        resultado.EsExitoso.Should().Be(!revocada);
        if (revocada) resultado.Error.Codigo.Should().Be("Cliente.NoEncontrado");
        (await GuardadaAsync(id)).ClienteId.Should().Be(revocada ? null : _clienteEmpresarialEnCartera);
        circuito.ChangeTracker.HasChanges().Should().BeFalse();
        await using var contexto = CrearContexto(_tenant);
        (await contexto.ContactosWhatsApp.AsNoTracking().ToListAsync())
            .Should().ContainSingle().Which.ClienteId.Should().Be(revocada ? otroCliente : _clienteEmpresarialEnCartera);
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

    private Task<Result> AsignarAsync(
        CaeManagerDbContext circuito, Guid id, Guid version, IAlcanceDatosService? alcance = null, Guid? clienteEmpresarialId = null) =>
        EscriturasTrasReasignarElHiloEnOtroCircuitoTests.EnviarAsync(
            new AsignarClienteConversacionCommand(id, clienteEmpresarialId ?? _clienteEmpresarialEnCartera, version), circuito, alcance ?? Cartera,
            // La transacción real: solo la abre el segundo intento, cuando ningún otro circuito escribe ya por la misma conexión.
            ademas: servicios => servicios.AddSingleton<ITransaccionDeComando>(new TransaccionDeComando(circuito, alcance as IInvalidadorAlcance)));

    /// <summary>Un Gestor CAE con cartera del Tenant entero, que es quien ve los hilos en triaje, y lo que su alcance lee de la base.</summary>
    private async Task<Guid> SembrarGestorConCarteraAsync(Guid conversacionId)
    {
        await CrearTablasAsync("AsignacionesOperacion", "AsignacionesCartera", "DelegacionesTenant");
        var linea = (await GuardadaAsync(conversacionId)).ConexionIntegracionId!.Value;
        var gestor = Guid.NewGuid();
        var ahora = DateTime.UtcNow;
        await using var siembra = CrearContexto(_tenant);
        var operacion = AsignacionOperacion.Raiz(_tenant, ServicioCae.Outbound, ahora.AddDays(-1), ahora);
        siembra.AddRange(
            ConId(Empresa.CrearComoCliente("Cliente de prueba", "B12345674", false, null, null), _clienteEmpresarialEnCartera),
            ConId(new ConexionIntegracion("+34600000001", "Línea de prueba", proveedor: ProveedorIntegracion.WhatsApp), linea),
            operacion,
            AsignacionCartera.Interna(operacion, gestor, AmbitoAsignacion.Universal, ahora.AddDays(-1), null, ahora));
        await siembra.SaveChangesAsync();
        return gestor;
    }

    private static T ConId<T>(T entidad, Guid id) where T : Entity
    {
        typeof(Entity).GetProperty(nameof(Entity.Id))!.SetValue(entidad, id);
        return entidad;
    }

    private sealed class GestorCaeDelTenant(Guid id, Guid tenant) : ICurrentUserService
    {
        public Task<Guid?> ObtenerUsuarioActualIdAsync() => Task.FromResult<Guid?>(id);
        public Task<string?> ObtenerRolEfectivoAsync() => Task.FromResult<string?>("GestorCae");
        public Task<string?> ObtenerRolOrigenAsync() => Task.FromResult<string?>("GestorCae");
        public Task<Guid?> ObtenerTenantOrigenIdAsync() => Task.FromResult<Guid?>(tenant);
        public Task<bool> TieneDobleFactorActivoAsync() => Task.FromResult(true);
    }

    /// <summary>Las tablas que no crea la base, que son solo las de los Commands.</summary>
    private async Task CrearTablasAsync(params string[] tablas)
    {
        await using var contexto = CrearContexto(_tenant);
        var guion = contexto.Database.GenerateCreateScript();
        foreach (var tabla in tablas)
        {
            var inicio = guion.IndexOf($"CREATE TABLE \"{tabla}\"", StringComparison.Ordinal);
            inicio.Should().BeGreaterThanOrEqualTo(0, $"el guion generado debe incluir la tabla {tabla}");
            await using var orden = contexto.Database.GetDbConnection().CreateCommand();
            orden.CommandText = guion[inicio..(guion.IndexOf("\n);", inicio, StringComparison.Ordinal) + 3)]
                .Replace("CREATE TABLE", "CREATE TABLE IF NOT EXISTS");
            await orden.ExecuteNonQueryAsync();
        }
    }

    /// <summary>La base de estas pruebas no crea índices. Se busca por su nombre en el modelo: es el que reconoce el Command.</summary>
    private async Task CrearIndiceDelTelefonoAsync()
    {
        await using var contexto = CrearContexto(_tenant);
        var guion = contexto.Database.GenerateCreateScript();
        var inicio = guion.IndexOf($"CREATE UNIQUE INDEX \"{AsignarClienteConversacionCommandHandler.IndiceTelefonoUnico}\"", StringComparison.Ordinal);
        inicio.Should().BeGreaterThanOrEqualTo(0, "el Command reconoce el choque por el nombre del índice");
        await using var orden = contexto.Database.GetDbConnection().CreateCommand();
        orden.CommandText = guion[inicio..(guion.IndexOf(';', inicio) + 1)];
        await orden.ExecuteNonQueryAsync();
    }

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

    private async Task<ConversacionDetalleDto> LeerDetalleAsync(
        CaeManagerDbContext circuito, Guid id, IComunicacionesQueryContext? instantanea = null)
    {
        await CrearTablasAsync("SugerenciasVisitaCorreo", "TiposDocumento", "ClasificacionesRelevanciaCae");
        var detalle = await new ObtenerConversacionPorIdQueryHandler(
                circuito, circuito, circuito, circuito, circuito,
                Doble.De<ILectorDocumentosLegibles>((IReadOnlyList<ResumenDocumentoLegible>)[]), circuito, circuito,
                Cartera, new SinSanear(), Doble.De<IMotorCoincidenciaConversacionesService>(), Doble.De<IPoliticaNotaInterna>(),
                Crear<LecturaConVisibilidad>(circuito, instantanea ?? circuito))
            .Handle(new ObtenerConversacionPorIdQuery(id), CancellationToken.None);
        detalle.Should().NotBeNull();
        return detalle!;
    }

    /// <summary>La lectura sin transacción, porque aquí todos los contextos comparten una conexión SQLite y no admite que otro guarde a media lectura; la instantánea real se prueba en integración.</summary>
    public class SinInstantanea : DispatchProxy
    {
        public static IComunicacionesQueryContext Crear() => Create<IComunicacionesQueryContext, SinInstantanea>();

        protected override object? Invoke(MethodInfo? metodo, object?[]? argumentos) =>
            metodo!.Name == nameof(IComunicacionesQueryContext.EnInstantaneaDeLecturaEstrictaAsync)
                ? ((Delegate)argumentos![0]!).DynamicInvoke(argumentos[1])
                : throw new NotSupportedException($"El doble no responde a {metodo.Name}.");
    }

    private sealed class SinSanear : ISanitizadorHtmlService
    {
        public string Sanear(string? html) => html ?? string.Empty;
    }

    /// <summary>SQLite no da el código de estado ni el nombre del índice: se lanza lo que lanzaría Npgsql con el mismo choque.</summary>
    private sealed class UnicidadComoPostgreSql : DbCommandInterceptor
    {
        private const int RestriccionUnica = 2067;

        public int Veces { get; private set; }

        public override Task CommandFailedAsync(DbCommand command, CommandErrorEventData eventData, CancellationToken cancellationToken = default)
        {
            if (eventData.Exception is not SqliteException { SqliteExtendedErrorCode: RestriccionUnica } choque
                || !choque.Message.Contains("ContactosWhatsApp.Telefono", StringComparison.Ordinal))
                return Task.CompletedTask;

            Veces++;
            throw new ViolacionDeUnicidad(choque);
        }

        private sealed class ViolacionDeUnicidad : DbException
        {
            public ViolacionDeUnicidad(Exception causa) : base("duplicate key value violates unique constraint", causa) =>
                Data["ConstraintName"] = AsignarClienteConversacionCommandHandler.IndiceTelefonoUnico;

            public override string SqlState => "23505";
        }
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