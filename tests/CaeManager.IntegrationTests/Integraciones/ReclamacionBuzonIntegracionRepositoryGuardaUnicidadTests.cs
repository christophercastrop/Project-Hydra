using CaeManager.Application.Common;
using CaeManager.Application.Integraciones;
using CaeManager.Application.Integraciones.Commands.ConectarBuzonMicrosoft365;
using CaeManager.Application.Integraciones.Commands.DesconectarBuzon;
using CaeManager.Application.Integraciones.Commands.ReactivarConexion;
using CaeManager.Domain.Common;
using CaeManager.Domain.Empresas;
using CaeManager.Domain.Integraciones;
using CaeManager.Infrastructure.MultiTenancy;
using CaeManager.Infrastructure.Persistence;
using CaeManager.Infrastructure.Persistence.Interceptors;
using CaeManager.Infrastructure.Persistence.Repositories;
using CaeManager.Web.Features.Integraciones.Endpoints;
using FluentAssertions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;
using Doble = CaeManager.IntegrationTests.Integraciones.IngestaDeVariosCorreosTests.Doble;

namespace CaeManager.IntegrationTests.Integraciones;

/// <summary>
/// Incremento 1 de PROPUESTA-BUZONES-COMPARTIDOS-M365 § 5.4, capa
/// Infrastructure/PostgreSQL. La reconexión se ejecuta con el rol de aplicación y RLS.
/// La propiedad que de verdad cierra
/// el bug (mismo BuzonEmail conectado en dos Tenants a la vez) solo la
/// garantiza el índice único de <see cref="ReclamacionBuzonIntegracion"/>
/// contra PostgreSQL real, no un doble en memoria — mismo criterio que
/// <c>AislamientoSolicitudConexionMicrosoft365Tests</c>.
/// </summary>
public class ReclamacionBuzonIntegracionRepositoryGuardaUnicidadTests : IAsyncLifetime
{
    private readonly string _cadenaConexion = BaseDatosPostgresDePruebas.CadenaConexionUnica();
    private readonly Guid _tenantA = Guid.NewGuid();
    private readonly Guid _tenantB = Guid.NewGuid();
    private readonly EphemeralDataProtectionProvider _proteccion = new();

    public async Task InitializeAsync()
    {
        await using var dbContext = CrearContexto(_tenantA);
        await dbContext.Database.MigrateAsync();
    }

    public async Task DisposeAsync() =>
        await BaseDatosPostgresDePruebas.EliminarAsync(_cadenaConexion);

    private CaeManagerDbContext CrearContexto(Guid? tenantId)
    {
        var tenantActual = new TenantActualAmbiental { TenantId = tenantId };
        var options = new DbContextOptionsBuilder<CaeManagerDbContext>()
            .UseNpgsql(_cadenaConexion, npgsql => npgsql.MigrationsAssembly("CaeManager.Migrations.PostgreSQL"))
            .AddInterceptors(new TenantSelladoInterceptor(tenantActual))
            .Options;

        return new CaeManagerDbContext(options, _proteccion, tenantActual);
    }

    private CaeManagerDbContext CrearContextoRuntime(Guid tenantId)
    {
        var tenant = new TenantActualAmbiental { TenantId = tenantId };
        var usuario = new CurrentUserServiceFalso(Guid.NewGuid(), "Administrador", tenantId);
        var opciones = new DbContextOptionsBuilder<CaeManagerDbContext>()
            .UseNpgsql(BaseDatosPostgresDePruebas.CadenaComoRuntime(_cadenaConexion))
            .AddInterceptors(
                new TenantRlsConnectionInterceptor(tenant, new SinSeleccion(), usuario,
                    BaseDatosPostgresDePruebas.FirmanteContextoRls),
                new TenantSelladoInterceptor(tenant), new ConcurrenciaOptimistaInterceptor())
            .Options;
        return new CaeManagerDbContext(opciones, _proteccion, tenant);
    }

    private sealed class SinSeleccion : IClienteActivoSeleccionado
    {
        public Guid? TenantIdSeleccionado => null;
        public Guid? AsignacionOperacionIdSeleccionada => null;
        public Guid? SesionPrivilegiadaIdSeleccionada => null;
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Reconectar_tras_desconectar_conserva_la_fila_y_respeta_la_reclamacion_global(bool reclamadoPorOtro)
    {
        await using var db = CrearContextoRuntime(_tenantA);
        var conexiones = new ConexionIntegracionRepository(db);
        var credenciales = new CredencialIntegracionRepository(db);
        var suscripciones = new SuscripcionWebhookRepository(db);
        var reclamaciones = new ReclamacionBuzonIntegracionRepository(db);
        string? rol = "Administrador";
        var usuario = Doble.De<ICurrentUserService>((metodo, _) =>
            metodo == nameof(ICurrentUserService.ObtenerRolEfectivoAsync) ? Task.FromResult(rol) : null);
        var visibilidad = Doble.De<IAlcanceDatosService>((metodo, _) =>
            metodo == nameof(IAlcanceDatosService.ConexionIntegracionVisibleAsync) ? Task.FromResult(true) : null);
        var revocarAlEntrar = false;
        var cerrojo = Doble.De<ICerrojoVerificacionBuzon>((_, argumentos) =>
            EjecutarAsync((Func<CancellationToken, Task>)argumentos[1]!));
        var eliminadas = new List<string>();
        var creadas = 0;
        var renovaciones = 0;
        var graph = Doble.De<IMicrosoft365GraphClient>((metodo, argumentos) => metodo switch
        {
            nameof(IMicrosoft365GraphClient.RefrescarTokensAsync) => Task.FromResult(Result.Exito(
                new TokensGraphDto("acceso", "rotado", DateTime.UtcNow.AddHours(1)))),
            nameof(IMicrosoft365GraphClient.CrearSuscripcionAsync) => Task.FromResult(Result.Exito(
                new SuscripcionGraphDto($"graph-{++creadas}", DateTime.UtcNow.AddDays(2)))),
            nameof(IMicrosoft365GraphClient.EliminarSuscripcionAsync) => EliminarAsync((string)argumentos[1]!),
            nameof(IMicrosoft365GraphClient.RenovarSuscripcionAsync) => RenovarAsync(),
            nameof(IMicrosoft365GraphClient.UrlNotificacion) => $"https://app.example.test/webhook/{argumentos[0]}",
            _ => null
        });
        var alta = new ConectarBuzonMicrosoft365Command("cae@example.test", "cae@example.test", null,
            "acceso", "primero", "https://app.example.test", "inbox-1");
        var conectar = new ConectarBuzonMicrosoft365CommandHandler(conexiones, credenciales, suscripciones, reclamaciones,
            db, Doble.De<IEmpresaRepository>(), visibilidad, usuario, Doble.De<IDirectorioUsuariosService>(), graph,
            new TenantActualAmbiental { TenantId = _tenantA }, cerrojo,
            new SuscripcionAlRehabilitarService(suscripciones, graph, db, db, NullLogger<SuscripcionAlRehabilitarService>.Instance),
            db, NullLogger<ConectarBuzonMicrosoft365CommandHandler>.Instance);
        var desconectar = new DesconectarBuzonCommandHandler(conexiones, suscripciones, reclamaciones, visibilidad, usuario,
            graph, new AccesoGraphService(credenciales, graph), db, cerrojo, db,
            new ReparacionMarcaHuecoService(conexiones, db, cerrojo, db, NullLogger<ReparacionMarcaHuecoService>.Instance),
            TimeProvider.System, NullLogger<DesconectarBuzonCommandHandler>.Instance);
        var id = (await conectar.Handle(alta, CancellationToken.None)).Valor;
        db.ChangeTracker.Clear();
        (await desconectar.Handle(new DesconectarBuzonCommand(id), CancellationToken.None)).EsExitoso.Should().BeTrue();
        eliminadas.Should().Equal("graph-1");
        (await db.ReclamacionesBuzonIntegracion.AnyAsync()).Should().BeFalse();
        db.ChangeTracker.Clear();

        revocarAlEntrar = true;
        var denegado = await conectar.Handle(alta, CancellationToken.None);
        denegado.Error.Codigo.Should().Be(ConectarBuzonMicrosoft365CommandHandler.CodigoSoloAdministrador);
        renovaciones.Should().Be(0);
        creadas.Should().Be(1);
        revocarAlEntrar = false;
        rol = "Administrador";

        if (reclamadoPorOtro)
        {
            await using var otro = CrearContextoRuntime(_tenantB);
            var ajena = new ConexionIntegracion(alta.BuzonEmail, alta.Nombre);
            ajena.FijarIdentidadBuzon(alta.IdentidadBuzon);
            otro.ConexionesIntegracion.Add(ajena);
            var reserva = new ReclamacionBuzonIntegracionRepository(otro);
            reserva.Reclamar(new ReclamacionBuzonIntegracion(
                ajena.BuzonEmail, ajena.IdentidadBuzon, _tenantB, ajena.Id, DateTime.UtcNow));
            (await reserva.GuardarCambiosSiBuzonLibreAsync()).Should().Be(ResultadoReclamacionBuzon.Guardada);
            // ReclamacionBuzonIntegracion no tiene filtro de EF. La separación depende de RLS.
            (await otro.ReclamacionesBuzonIntegracion.SingleAsync()).TenantPropietarioId.Should().Be(_tenantB);
            (await db.ReclamacionesBuzonIntegracion.AnyAsync()).Should().BeFalse();
        }

        var resultado = await conectar.Handle(alta with { RefreshToken = "segundo" }, CancellationToken.None);
        db.ChangeTracker.Clear();
        var conexion = await db.ConexionesIntegracion.SingleAsync();
        conexion.Id.Should().Be(id);
        var credencial = await db.CredencialesIntegracion.SingleAsync();
        var suscripcion = await db.SuscripcionesWebhook.SingleAsync();
        await using var global = CrearContexto(null);
        var reclamacion = await global.ReclamacionesBuzonIntegracion.SingleAsync();
        renovaciones.Should().Be(1);
        creadas.Should().Be(2);
        if (reclamadoPorOtro)
        {
            resultado.Error.Codigo.Should().Be(ConectarBuzonMicrosoft365CommandHandler.CodigoBuzonYaConectado);
            eliminadas.Should().Equal("graph-1", "graph-2");
            reclamacion.TenantPropietarioId.Should().Be(_tenantB);
            conexion.Estado.Should().Be(EstadoConexionIntegracion.Deshabilitada);
            credencial.RefreshToken.Should().Be("rotado");
            suscripcion.GraphSubscriptionId.Should().Be("graph-1");
        }
        else
        {
            resultado.Valor.Should().Be(id);
            eliminadas.Should().Equal("graph-1");
            reclamacion.TenantPropietarioId.Should().Be(_tenantA);
            reclamacion.ConexionIntegracionId.Should().Be(id);
            conexion.OperativaVerificada(DateTime.UtcNow).Should().BeTrue();
            credencial.RefreshToken.Should().Be("segundo");
            suscripcion.GraphSubscriptionId.Should().Be("graph-2");
        }

        async Task<bool> EjecutarAsync(Func<CancellationToken, Task> trabajo)
        {
            if (revocarAlEntrar)
                rol = null;
            await trabajo(CancellationToken.None);
            return true;
        }

        Task<Result<SuscripcionGraphDto>> RenovarAsync()
        {
            renovaciones++;
            return Task.FromResult(Result.Fallo<SuscripcionGraphDto>(
                Error.Crear("NoExiste", "La suscripción ya se borró.")));
        }

        Task<Result> EliminarAsync(string identificador)
        {
            eliminadas.Add(identificador);
            return Task.FromResult(Result.Exito());
        }
    }

    [Theory]
    [InlineData("es-ES", "conexión con ese nombre", "Espera unos segundos")]
    [InlineData("ca-ES", "connexió amb aquest nom", "Espera uns segons")]
    public void Los_avisos_de_conflicto_y_reintento_se_distinguen_en_conexiones(
        string idioma, string texto, string reintento)
    {
        var fallo = Result.Fallo<Guid>(Error.Crear(
            ConectarBuzonMicrosoft365CommandHandler.CodigoNombreOcupado, "Nombre ocupado"));
        ConectarMicrosoft365Endpoints.RedireccionTrasConectar(fallo).Should().Be("/integraciones?error=ya-conectado");
        var recursos = new System.Resources.ResourceManager(typeof(CaeManager.Web.Features.Integraciones.Recursos.TextosConexiones));
        recursos.GetString("ErrorBuzonONombreOcupado", System.Globalization.CultureInfo.GetCultureInfo(idioma))
            .Should().Contain(texto);
        var ocupado = Result.Fallo<Guid>(Error.Crear(
            ReactivarConexionCommandHandler.CodigoVerificacionEnCurso, "Verificación en curso"));
        ConectarMicrosoft365Endpoints.RedireccionTrasConectar(ocupado).Should().Be("/integraciones?error=suscripcion");
        recursos.GetString("ErrorSuscripcion", System.Globalization.CultureInfo.GetCultureInfo(idioma))
            .Should().Contain(reintento);
    }

    [Fact]
    public async Task Un_tenant_no_puede_reclamar_un_buzon_ya_conectado_por_otro_y_no_deja_filas_huerfanas()
    {
        Guid conexionAId;
        await using (var contextoA = CrearContexto(_tenantA))
        {
            var conexionA = new ConexionIntegracion("cae@arcosspa.com", "Buzón CAE");
            contextoA.ConexionesIntegracion.Add(conexionA);
            new ReclamacionBuzonIntegracionRepository(contextoA)
                .Reclamar(new ReclamacionBuzonIntegracion(conexionA.BuzonEmail, null, _tenantA, conexionA.Id, DateTime.UtcNow));
            await contextoA.SaveChangesAsync();
            conexionAId = conexionA.Id;
        }

        await using var contextoB = CrearContexto(_tenantB);
        var conexionB = new ConexionIntegracion("cae@arcosspa.com", "Buzón CAE (intento del tenant B)");
        contextoB.ConexionesIntegracion.Add(conexionB);
        var reclamacionRepositorioB = new ReclamacionBuzonIntegracionRepository(contextoB);
        reclamacionRepositorioB.Reclamar(
            new ReclamacionBuzonIntegracion(conexionB.BuzonEmail, null, _tenantB, conexionB.Id, DateTime.UtcNow));

        var buzonLibre = await reclamacionRepositorioB.GuardarCambiosSiBuzonLibreAsync();

        buzonLibre.Should().Be(ResultadoReclamacionBuzon.BuzonYaReclamado, "el buzón ya está reclamado por el tenant A");

        // Sin fila huérfana: ni la ConexionIntegracion ni la reclamación del
        // tenant B llegaron a persistirse — el ChangeTracker.Clear() del
        // repositorio deshace TODO el Unit of Work compartido, no solo la
        // reclamación.
        await using var contextoVerificacionB = CrearContexto(_tenantB);
        (await contextoVerificacionB.ConexionesIntegracion.AnyAsync(c => c.Id == conexionB.Id)).Should().BeFalse(
            "un SaveChangesAsync rechazado no debe dejar la ConexionIntegracion del intento perdedor a medio guardar");

        // La reclamación original del tenant A sigue intacta.
        await using var contextoVerificacionGlobal = CrearContexto(null);
        var reclamacionesDelBuzon = await contextoVerificacionGlobal.ReclamacionesBuzonIntegracion
            .Where(r => r.BuzonEmail == "cae@arcosspa.com")
            .ToListAsync();
        reclamacionesDelBuzon.Should().ContainSingle().Which.ConexionIntegracionId.Should().Be(conexionAId);
    }

    [Fact]
    public async Task Dos_tenants_distintos_pueden_reclamar_cada_uno_su_propio_buzon()
    {
        await using var contextoA = CrearContexto(_tenantA);
        var conexionA = new ConexionIntegracion("cae@arcosspa.com", "Buzón CAE");
        contextoA.ConexionesIntegracion.Add(conexionA);
        var reclamacionRepositorioA = new ReclamacionBuzonIntegracionRepository(contextoA);
        reclamacionRepositorioA.Reclamar(new ReclamacionBuzonIntegracion(conexionA.BuzonEmail, null, _tenantA, conexionA.Id, DateTime.UtcNow));

        (await reclamacionRepositorioA.GuardarCambiosSiBuzonLibreAsync()).Should().Be(ResultadoReclamacionBuzon.Guardada);

        await using var contextoB = CrearContexto(_tenantB);
        var conexionB = new ConexionIntegracion("cae@refrielectric.com", "Buzón CAE");
        contextoB.ConexionesIntegracion.Add(conexionB);
        var reclamacionRepositorioB = new ReclamacionBuzonIntegracionRepository(contextoB);
        reclamacionRepositorioB.Reclamar(new ReclamacionBuzonIntegracion(conexionB.BuzonEmail, null, _tenantB, conexionB.Id, DateTime.UtcNow));

        (await reclamacionRepositorioB.GuardarCambiosSiBuzonLibreAsync()).Should().Be(ResultadoReclamacionBuzon.Guardada,
            "son dos buzones distintos, la guarda de unicidad no debe interferir entre ellos");
    }

    /// <summary>
    /// Hallazgo alto de la revisión Codex del buzón compartido: un alias (UPN, dirección proxy) del mismo buzón
    /// pasaba la guarda por dirección. La identidad estable del buzón la cierra con su propio índice único
    /// filtrado, que el repositorio traduce igual que el de la dirección.
    /// </summary>
    [Fact]
    public async Task Un_alias_del_buzon_ya_reclamado_por_otro_tenant_no_pasa_la_guarda_de_identidad()
    {
        await using (var contextoA = CrearContexto(_tenantA))
        {
            var conexionA = new ConexionIntegracion("cae@operador.test", "Buzón CAE");
            conexionA.FijarIdentidadBuzon("inbox-del-mismo-buzon");
            contextoA.ConexionesIntegracion.Add(conexionA);
            var repositorioA = new ReclamacionBuzonIntegracionRepository(contextoA);
            repositorioA.Reclamar(new ReclamacionBuzonIntegracion(
                conexionA.BuzonEmail, "inbox-del-mismo-buzon", _tenantA, conexionA.Id, DateTime.UtcNow));
            (await repositorioA.GuardarCambiosSiBuzonLibreAsync()).Should().Be(ResultadoReclamacionBuzon.Guardada);
        }

        await using var contextoB = CrearContexto(_tenantB);
        var conexionB = new ConexionIntegracion("alias.cae@operador.test", "Buzón CAE (alias)");
        conexionB.FijarIdentidadBuzon("inbox-del-mismo-buzon");
        contextoB.ConexionesIntegracion.Add(conexionB);
        var repositorioB = new ReclamacionBuzonIntegracionRepository(contextoB);
        repositorioB.Reclamar(new ReclamacionBuzonIntegracion(
            conexionB.BuzonEmail, "inbox-del-mismo-buzon", _tenantB, conexionB.Id, DateTime.UtcNow));

        (await repositorioB.GuardarCambiosSiBuzonLibreAsync()).Should().Be(ResultadoReclamacionBuzon.BuzonYaReclamado,
            "es el mismo buzón con otra dirección: la identidad ya está reclamada por el tenant A");

        await using var contextoVerificacionB = CrearContexto(_tenantB);
        (await contextoVerificacionB.ConexionesIntegracion.AnyAsync(c => c.Id == conexionB.Id)).Should().BeFalse();
    }

    [Fact]
    public async Task Las_reclamaciones_antiguas_sin_identidad_no_chocan_entre_si()
    {
        await using var contextoA = CrearContexto(_tenantA);
        var conexionA = new ConexionIntegracion("uno@operador.test", "Buzón uno");
        contextoA.ConexionesIntegracion.Add(conexionA);
        var repositorioA = new ReclamacionBuzonIntegracionRepository(contextoA);
        repositorioA.Reclamar(new ReclamacionBuzonIntegracion(conexionA.BuzonEmail, null, _tenantA, conexionA.Id, DateTime.UtcNow));
        (await repositorioA.GuardarCambiosSiBuzonLibreAsync()).Should().Be(ResultadoReclamacionBuzon.Guardada);

        await using var contextoB = CrearContexto(_tenantB);
        var conexionB = new ConexionIntegracion("dos@operador.test", "Buzón dos");
        contextoB.ConexionesIntegracion.Add(conexionB);
        var repositorioB = new ReclamacionBuzonIntegracionRepository(contextoB);
        repositorioB.Reclamar(new ReclamacionBuzonIntegracion(conexionB.BuzonEmail, null, _tenantB, conexionB.Id, DateTime.UtcNow));

        (await repositorioB.GuardarCambiosSiBuzonLibreAsync()).Should().Be(ResultadoReclamacionBuzon.Guardada, "el índice de identidad está filtrado a IS NOT NULL");
    }

    /// <summary>
    /// Punto 3 de la revisión Codex sobre PR #820: el catch genérico de
    /// <see cref="ReclamacionBuzonIntegracionRepository.GuardarCambiosSiBuzonLibreAsync"/>
    /// debe limpiar el <c>ChangeTracker</c> también cuando el
    /// <see cref="DbUpdateException"/> viene de OTRO índice único ajeno al
    /// buzón (aquí, (TenantId, Nombre) de ConexionIntegracion) — y relanzar,
    /// no tragarse el fallo real del plan.
    /// </summary>
    [Fact]
    public async Task Un_fallo_de_guardado_ajeno_al_buzon_se_relanza_y_limpia_el_change_tracker()
    {
        await using (var contextoPrevio = CrearContexto(_tenantA))
        {
            contextoPrevio.ConexionesIntegracion.Add(new ConexionIntegracion("cae@arcosspa.com", "Buzón CAE"));
            await contextoPrevio.SaveChangesAsync();
        }

        await using var contexto = CrearContexto(_tenantA);
        var conexionConNombreDuplicado = new ConexionIntegracion("otro-buzon@arcosspa.com", "Buzón CAE");
        contexto.ConexionesIntegracion.Add(conexionConNombreDuplicado);
        var reclamacionRepositorio = new ReclamacionBuzonIntegracionRepository(contexto);
        reclamacionRepositorio.Reclamar(
            new ReclamacionBuzonIntegracion(conexionConNombreDuplicado.BuzonEmail, null, _tenantA, conexionConNombreDuplicado.Id, DateTime.UtcNow));

        var fallo = await FluentActions.Awaiting(() => reclamacionRepositorio.GuardarCambiosSiBuzonLibreAsync())
            .Should().ThrowAsync<DbUpdateException>("(TenantId, Nombre) es un índice único ajeno al de buzón y debe propagarse, no tragarse");
        fallo.Which.Should().BeOfType<NombreConexionOcupadoException>();

        // El mismo DbContext (scoped por circuito Blazor) debe quedar limpio:
        // una operación válida posterior en el mismo contexto no debe
        // arrastrar la ConexionIntegracion/ReclamacionBuzonIntegracion del
        // intento fallido.
        var conexionValidaPosterior = new ConexionIntegracion("valida-despues@arcosspa.com", "Otro nombre distinto");
        contexto.ConexionesIntegracion.Add(conexionValidaPosterior);
        var reclamacionRepositorioPosterior = new ReclamacionBuzonIntegracionRepository(contexto);
        reclamacionRepositorioPosterior.Reclamar(
            new ReclamacionBuzonIntegracion(conexionValidaPosterior.BuzonEmail, null, _tenantA, conexionValidaPosterior.Id, DateTime.UtcNow));

        (await reclamacionRepositorioPosterior.GuardarCambiosSiBuzonLibreAsync()).Should().Be(ResultadoReclamacionBuzon.Guardada,
            "sin el Clear(), la ConexionIntegracion del intento fallido seguiría trackeada como Added y este SaveChangesAsync fallaría también");

        await using var contextoVerificacion = CrearContexto(_tenantA);
        (await contextoVerificacion.ConexionesIntegracion.AnyAsync(c => c.Id == conexionConNombreDuplicado.Id)).Should().BeFalse(
            "la conexión del intento fallido no debe haberse persistido");
    }
}
