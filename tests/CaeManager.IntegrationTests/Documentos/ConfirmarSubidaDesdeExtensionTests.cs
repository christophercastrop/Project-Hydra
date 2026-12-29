using CaeManager.Application.Centros.Queries.ObtenerCambiosEstadoPlataformaDeCentro;
using CaeManager.Application.Common;
using CaeManager.Application.Documentos.Acreditacion;
using CaeManager.Application.Documentos.Commands.CambiarEstadoAcreditacionEnCentro;
using CaeManager.Application.Documentos.Commands.ConfirmarSubidaDesdeExtension;
using CaeManager.Domain.Asignaciones;
using CaeManager.Domain.Auditoria;
using CaeManager.Domain.Centros;
using CaeManager.Domain.Common;
using CaeManager.Domain.Documentos;
using CaeManager.Domain.Empresas;
using CaeManager.Domain.Integraciones;
using CaeManager.Domain.Trabajadores;
using CaeManager.Infrastructure.Auditing;
using CaeManager.Infrastructure.MultiTenancy;
using CaeManager.Infrastructure.Persistence;
using CaeManager.Infrastructure.Persistence.Interceptors;
using CaeManager.Infrastructure.Persistence.Repositories;
using FluentAssertions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Xunit;

namespace CaeManager.IntegrationTests.Documentos;

/// <summary>
/// Incremento E1 de la extensión: «Lo he enviado» persiste un cambio de estado con origen Extensión, el Historial del
/// Centro lo devuelve con ese origen, el deshacer de la extensión lo deja deshecho sin borrarlo, y la columna
/// <c>Origen</c> conserva en la base el valor por defecto Centro 360 (0), para que la imagen anterior siga insertando
/// durante el relevo azul/verde o tras volver atrás.
/// </summary>
public class ConfirmarSubidaDesdeExtensionTests : IAsyncLifetime
{
    private readonly string _cadenaConexion = BaseDatosPostgresDePruebas.CadenaConexionUnica();
    private readonly Guid _tenant = Guid.NewGuid();
    private readonly Guid _usuario = Guid.NewGuid();

    public async Task InitializeAsync()
    {
        await using var contexto = CrearContexto();
        await contexto.Database.MigrateAsync();
    }

    public Task DisposeAsync() => BaseDatosPostgresDePruebas.EliminarAsync(_cadenaConexion);

    [Fact]
    public async Task Si_se_pierde_la_respuesta_del_commit_se_devuelve_el_recibo_sin_repetir_la_anotacion()
    {
        var (centroId, acreditacionId) = await SembrarAcreditacionPendienteAsync();
        var perdida = new PerdidaDeRespuestaDelCommit();
        await using var contexto = CrearContexto(perdida);
        var acreditaciones = new AcreditacionDocumentoPlataformaRepository(contexto);
        var documentos = new DocumentoRepository(contexto);
        await using var servicios = new ServiceCollection()
            .AddSingleton<ITransaccionDeComando>(new TransaccionDeComando(contexto))
            .AddSingleton<IAcreditacionDocumentoPlataformaRepository>(acreditaciones)
            .AddSingleton<IDocumentoRepository>(documentos)
            .BuildServiceProvider();
        var historial = new HistorialDeAcreditacionBehavior<ConfirmarSubidaDesdeExtensionCommand, Result<CambioEstadoAnotadoDto>>(servicios);
        var handler = new ConfirmarSubidaDesdeExtensionCommandHandler(acreditaciones, documentos,
            new AlcanceDatosServiceFalso(), contexto, contexto, contexto, new CurrentUserServiceFalso(_usuario), contexto);
        var anterior = await contexto.AcreditacionesDocumentoPlataforma.AsNoTracking().SingleAsync(a => a.Id == acreditacionId);
        var orden = new ConfirmarSubidaDesdeExtensionCommand(acreditacionId, anterior.Version, "app.portal-prueba.test");
        var intentos = 0;

        var respuesta = await historial.Handle(orden, ct =>
        {
            intentos++;
            return handler.Handle(orden, ct);
        }, CancellationToken.None);

        perdida.Provocada.Should().BeTrue();
        intentos.Should().Be(1);
        respuesta.EsExitoso.Should().BeTrue();
        var fila = (await LeerHistorialAsync(centroId)).Should().ContainSingle().Subject;
        fila.Id.Should().Be(respuesta.Valor.CambioId);
        await using var lectura = CrearContexto();
        var actual = await lectura.AcreditacionesDocumentoPlataforma.SingleAsync(a => a.Id == acreditacionId);
        actual.Version.Should().NotBe(anterior.Version).And.Be(respuesta.Valor.Version);
    }

    [Fact]
    public async Task Lo_he_enviado_queda_en_el_historial_del_centro_con_origen_extension_y_se_deshace_sin_borrarse()
    {
        var (centroId, acreditacionId) = await SembrarAcreditacionPendienteAsync();

        CambioEstadoAnotadoDto anotado;
        await using (var contexto = CrearContexto())
        {
            var confirmado = await new ConfirmarSubidaDesdeExtensionCommandHandler(
                    new AcreditacionDocumentoPlataformaRepository(contexto), new DocumentoRepository(contexto),
                    new AlcanceDatosServiceFalso(), contexto, contexto, contexto, new CurrentUserServiceFalso(_usuario), contexto)
                .Handle(new ConfirmarSubidaDesdeExtensionCommand(
                    acreditacionId,
                    (await contexto.AcreditacionesDocumentoPlataforma.AsNoTracking().SingleAsync(a => a.Id == acreditacionId)).Version,
                    "app.portal-prueba.test"), CancellationToken.None);
            confirmado.EsExitoso.Should().BeTrue(confirmado.EsFallido ? confirmado.Error.Mensaje : null);
            anotado = confirmado.Valor;
        }

        var historial = await LeerHistorialAsync(centroId);
        var fila = historial.Should().ContainSingle().Subject;
        fila.Id.Should().Be(anotado.CambioId);
        fila.Origen.Should().Be(OrigenCambioEstadoAcreditacion.Extension);
        fila.Estado.Should().Be(EstadoAcreditacion.Subida);
        fila.Deshecho.Should().BeFalse();

        await using (var contexto = CrearContexto())
        {
            var deshecho = await new DeshacerSubidaDesdeExtensionCommandHandler(
                    new AcreditacionDocumentoPlataformaRepository(contexto), new DocumentoRepository(contexto),
                    new AlcanceDatosServiceFalso(), contexto, contexto, contexto)
                .Handle(new DeshacerSubidaDesdeExtensionCommand(acreditacionId, anotado.CambioId, anotado.Version),
                    CancellationToken.None);
            deshecho.EsExitoso.Should().BeTrue(deshecho.EsFallido ? deshecho.Error.Mensaje : null);
        }

        await using (var lectura = CrearContexto())
        {
            (await lectura.AcreditacionesDocumentoPlataforma.SingleAsync(x => x.Id == acreditacionId))
                .Estado.Should().Be(EstadoAcreditacion.PendienteDeSubir);
        }

        var tras = (await LeerHistorialAsync(centroId)).Should().ContainSingle().Subject;
        tras.Origen.Should().Be(OrigenCambioEstadoAcreditacion.Extension);
        tras.Deshecho.Should().BeTrue("deshacer nunca borra: el cambio sigue en el Historial, marcado");
    }

    private async Task<(Guid CentroId, Guid AcreditacionId, Guid Version)> SembrarVersionSustituidaAsync()
    {
        var (centroId, acreditacionId) = await SembrarAcreditacionPendienteAsync();
        Guid version;
        await using (var contexto = CrearContexto())
        {
            var acreditacion = await contexto.AcreditacionesDocumentoPlataforma.SingleAsync(a => a.Id == acreditacionId);
            version = acreditacion.Version;
            var anterior = await contexto.Documentos.SingleAsync(d => d.Id == acreditacion.DocumentoId);
            var hoy = DiaDeNegocio.Hoy();
            var nuevo = Documento.DeTrabajador(
                anterior.TrabajadorId!.Value, anterior.TipoDocumentoId, hoy, VigenciaDocumento.VenceEl(hoy.AddYears(6)));
            contexto.Documentos.Add(nuevo);
            anterior.SustituirPor(nuevo, MotivoSustitucionDocumento.Renovacion, DateTime.UtcNow);
            await contexto.SaveChangesAsync();
        }

        return (centroId, acreditacionId, version);
    }

    [Fact]
    public async Task Dos_confirmaciones_solapadas_de_la_version_sustituida_solo_dejan_una_nota()
    {
        var (centroId, acreditacionId, version) = await SembrarVersionSustituidaAsync();
        var orden = new RegistrarEnvioDeVersionSustituidaCommand(new ConfirmarSubidaDesdeExtensionCommand(acreditacionId, version, "app.portal-prueba.test"));

        async Task<Result<bool>> RegistrarAsync(CaeManagerDbContext db)
        {
            var repo = new AcreditacionDocumentoPlataformaRepository(db);
            await using var servicios = new ServiceCollection()
                .AddSingleton<ITenantActual>(new TenantActualAmbiental { TenantId = _tenant })
                .AddSingleton<ITransaccionDeComando>(new TransaccionDeComando(db))
                .AddSingleton<IAcreditacionDocumentoPlataformaRepository>(repo)
                .BuildServiceProvider();
            var historial = new HistorialDeAcreditacionBehavior<RegistrarEnvioDeVersionSustituidaCommand, Result<bool>>(servicios);
            var handler = new ConfirmarSubidaDesdeExtensionCommandHandler(repo, new DocumentoRepository(db),
                new AlcanceDatosServiceFalso(), db, db, db, new CurrentUserServiceFalso(_usuario), db);
            return await historial.Handle(orden, ct => handler.Handle(orden, ct), CancellationToken.None);
        }

        await using var primero = CrearContexto();
        await using var tx = await primero.Database.BeginTransactionAsync();
        (await RegistrarAsync(primero)).Valor.Should().BeTrue();
        await using (var segundo = CrearContexto())
        {
            await using var otra = await segundo.Database.BeginTransactionAsync();
            await segundo.Database.ExecuteSqlRawAsync("SET LOCAL lock_timeout = '500ms'");
            var intento = await Record.ExceptionAsync(async () => { await RegistrarAsync(segundo); });
            intento.Should().NotBeNull("la primera nota todavía no se ha confirmado");
            intento!.GetBaseException().Should().BeOfType<PostgresException>().Which.SqlState
                .Should().Be(PostgresErrorCodes.LockNotAvailable);
        }
        await tx.CommitAsync();

        await using var reintento = CrearContexto();
        (await RegistrarAsync(reintento)).Valor.Should().BeFalse();
        (await LeerHistorialAsync(centroId)).Should().ContainSingle();
    }

    [Fact]
    public async Task El_envio_de_una_version_ya_renovada_se_guarda_una_vez_sin_tocar_la_acreditacion()
    {
        var (centroId, acreditacionId, version) = await SembrarVersionSustituidaAsync();
        foreach (var esperado in new[] { true, false })
        {
            await using var contexto = CrearContexto();
            var registrado = await new ConfirmarSubidaDesdeExtensionCommandHandler(
                    new AcreditacionDocumentoPlataformaRepository(contexto), new DocumentoRepository(contexto),
                    new AlcanceDatosServiceFalso(), contexto, contexto, contexto, new CurrentUserServiceFalso(_usuario), contexto)
                .Handle(new RegistrarEnvioDeVersionSustituidaCommand(new ConfirmarSubidaDesdeExtensionCommand(acreditacionId, version, "app.portal-prueba.test")),
                    CancellationToken.None);
            registrado.EsExitoso.Should().BeTrue(registrado.EsFallido ? registrado.Error.Mensaje : null);
            registrado.Valor.Should().Be(esperado);
        }

        await using (var lectura = CrearContexto())
        {
            var acreditacion = await lectura.AcreditacionesDocumentoPlataforma.SingleAsync(a => a.Id == acreditacionId);
            acreditacion.Estado.Should().Be(EstadoAcreditacion.PendienteDeSubir);
            acreditacion.Version.Should().Be(version);
        }

        var fila = (await LeerHistorialAsync(centroId)).Should().ContainSingle().Subject;
        fila.Estado.Should().Be(EstadoAcreditacion.Subida);
        fila.Origen.Should().Be(OrigenCambioEstadoAcreditacion.Extension);
    }

    [Fact]
    public async Task La_columna_Origen_conserva_el_valor_por_defecto_Centro360_para_la_imagen_anterior()
    {
        await using var conexion = new NpgsqlConnection(_cadenaConexion);
        await conexion.OpenAsync();
        await using var consulta = new NpgsqlCommand(
            """
            SELECT is_nullable, column_default FROM information_schema.columns
            WHERE table_schema = 'public' AND table_name = 'CambiosEstadoAcreditacionPlataforma' AND column_name = 'Origen'
            """, conexion);
        await using var lector = await consulta.ExecuteReaderAsync();

        (await lector.ReadAsync()).Should().BeTrue("la migración AnadeOrigenCambioEstadoAcreditacion crea la columna");
        lector.GetString(0).Should().Be("NO");
        lector.IsDBNull(1).Should().BeFalse(
            "la imagen anterior, durante el relevo azul/verde o tras volver atrás, inserta sin conocer la columna");
        lector.GetString(1).Should().Be("0", "todos los cambios de la imagen anterior salen de Centro 360 (0)");
    }

    private async Task<IReadOnlyList<CambioEstadoPlataformaCentroDto>> LeerHistorialAsync(Guid centroId)
    {
        await using var contexto = CrearContexto();
        return await new ObtenerCambiosEstadoPlataformaDeCentroQueryHandler(
                contexto, contexto, contexto, contexto, contexto, contexto, contexto,
                new AlcanceDatosServiceFalso(), new DirectorioVacio(), new CurrentUserServiceFalso(_usuario))
            .Handle(new ObtenerCambiosEstadoPlataformaDeCentroQuery(centroId), CancellationToken.None);
    }

    private async Task<(Guid CentroId, Guid AcreditacionId)> SembrarAcreditacionPendienteAsync()
    {
        await using var contexto = CrearContexto();
        var titular = Empresa.CrearComoCliente("Titular E1", "B12345674", esCritico: false, notas: null, ejecutivoUsuarioId: null);
        var proveedora = new Empresa("Contratista E1", "B10380202");
        var centro = new Centro(titular.Id, proveedora.Id, "Almacén Norte");
        var proveedor = new ProveedorPlataformaCae($"prueba-{Guid.NewGuid():N}", "Portal de prueba");
        var acceso = CanalGestionDocumental.DePlataforma(centro.Id, "Portal", proveedor.Id, null, null, null);
        var tipo = new TipoDocumento("Formación PRL", 12, aplicaVencimientoAutomatico: true, orden: 1, AmbitoAplicacion.Trabajador, RequisitoDocumental.Si);
        var trabajador = Trabajador.DeEmpresa(proveedora.Id, "Ana", "Pérez", "12345678Z");
        var hoy = DiaDeNegocio.Hoy();
        var documento = Documento.DeTrabajador(trabajador.Id, tipo.Id, hoy, VigenciaDocumento.VenceEl(hoy.AddYears(5)));
        var acreditacion = new AcreditacionDocumentoPlataforma(documento.Id, acceso.Id);
        contexto.Empresas.AddRange(titular, proveedora);
        contexto.Centros.Add(centro);
        contexto.ProveedoresPlataformaCae.Add(proveedor);
        contexto.DominiosProveedorPlataformaCae.Add(new DominioProveedorPlataformaCae(proveedor.Id, "portal-prueba.test"));
        contexto.CanalesGestionDocumental.Add(acceso);
        contexto.TiposDocumento.Add(tipo);
        contexto.Trabajadores.Add(trabajador);
        contexto.Asignaciones.Add(new Asignacion(trabajador.Id, centro.Id, hoy.AddDays(-1)));
        contexto.Documentos.Add(documento);
        contexto.AcreditacionesDocumentoPlataforma.Add(acreditacion);
        await contexto.SaveChangesAsync();
        return (centro.Id, acreditacion.Id);
    }

    private CaeManagerDbContext CrearContexto(PerdidaDeRespuestaDelCommit? perdida = null)
    {
        var tenantActual = new TenantActualAmbiental { TenantId = _tenant };
        var builder = new DbContextOptionsBuilder<CaeManagerDbContext>()
            .UseNpgsql(_cadenaConexion, npgsql =>
            {
                npgsql.MigrationsAssembly("CaeManager.Migrations.PostgreSQL");
                if (perdida is not null) npgsql.EnableRetryOnFailure();
            })
            .AddInterceptors(new AuditoriaInterceptor(new ActorAuditoriaFalso(ActorAuditoria.Normal(_usuario))),
                new TenantSelladoInterceptor(tenantActual), new ConcurrenciaOptimistaInterceptor());
        if (perdida is not null) builder.AddInterceptors(perdida);
        var options = builder.Options;

        return new CaeManagerDbContext(options, new EphemeralDataProtectionProvider(), tenantActual);
    }

    private sealed class ActorAuditoriaFalso(ActorAuditoria actor) : IActorAuditoria
    {
        public Task<ActorAuditoria> ObtenerAsync() => Task.FromResult(actor);

        public ActorAuditoria? ObtenerSiYaEstaResuelto() => actor;
    }

    private sealed class DirectorioVacio : IDirectorioUsuariosService
    {
        public Task<bool> EsVisibleEnTenantActualAsync(Guid usuarioId, CancellationToken cancellationToken = default) =>
            Task.FromResult(false);

        public Task<IReadOnlyDictionary<Guid, string>> ObtenerNombresVisiblesAsync(
            IReadOnlyCollection<Guid> usuarioIds, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyDictionary<Guid, string>>(new Dictionary<Guid, string>());

        public Task<bool> EsCuentaActivaConRolAsync(
            Guid usuarioId, Guid tenantId, string rol, CancellationToken cancellationToken = default) =>
            Task.FromResult(false);

        public Task<IReadOnlyList<Guid>> ObtenerCuentasActivasConRolAsync(
            Guid tenantId, string rol, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<Guid>>([]);

        public Task<Guid?> ObtenerTenantDeUsuarioAsync(Guid usuarioId, CancellationToken cancellationToken = default) =>
            Task.FromResult<Guid?>(null);
    }
}
