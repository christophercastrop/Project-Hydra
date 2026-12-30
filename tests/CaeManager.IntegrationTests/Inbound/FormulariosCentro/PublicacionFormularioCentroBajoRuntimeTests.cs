using CaeManager.Application.Common;
using CaeManager.Application.Inbound.Autorizacion;
using CaeManager.Application.Inbound.Comercial.Queries.LineaInboundVigente;
using CaeManager.Application.Inbound.ConfiguracionCentro;
using CaeManager.Application.Inbound.FormulariosCentro;
using CaeManager.Domain.Auditoria;
using CaeManager.Domain.Centros;
using CaeManager.Domain.Common;
using CaeManager.Domain.Documentos;
using CaeManager.Domain.Empresas;
using CaeManager.Domain.Inbound.ControlAcceso;
using CaeManager.Domain.Inbound.FormulariosCentro;
using CaeManager.Domain.Inbound.Requisitos;
using CaeManager.Domain.Plantillas;
using CaeManager.Domain.Tenants;
using CaeManager.Domain.Trabajadores;
using CaeManager.Infrastructure.Auditing;
using CaeManager.Infrastructure.Autorizacion;
using CaeManager.Infrastructure.Identity;
using CaeManager.Infrastructure.Inbound.Persistence;
using CaeManager.Infrastructure.MultiTenancy;
using CaeManager.Infrastructure.Persistence;
using CaeManager.Infrastructure.Persistence.Interceptors;
using FluentAssertions;
using MediatR;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Xunit;

namespace CaeManager.IntegrationTests.Inbound.FormulariosCentro;

public partial class PublicacionFormularioCentroBajoRuntimeTests : IAsyncLifetime
{
    private readonly string _cadena;
    public PublicacionFormularioCentroBajoRuntimeTests() : this(BaseDatosPostgresDePruebas.CadenaConexionUnica()) { }
    internal PublicacionFormularioCentroBajoRuntimeTests(string cadena) => _cadena = cadena;
    private readonly Tenant _tce = new("Tenant del Cliente empresarial");
    private readonly Tenant _otro = new("Tenant de la Empresa contratista");
    private readonly Guid _usuario = Guid.NewGuid();
    private readonly Guid _ajeno = Guid.NewGuid();
    private readonly DateTime _ahora = DateTime.UtcNow;
    private readonly TipoDocumento _tipo = new("Formulario", null, false, 1, AmbitoAplicacion.Trabajador,
        sensibilidad: SensibilidadDocumental.DatosPersonales);
    private PlantillaRequisitos _requisitos = null!;
    private PlantillaDocumento _plantilla = null!;
    private PlantillaDocumentoVersion _version = null!;
    private Guid _columna;
    private Guid _firma;

    public async Task InitializeAsync()
    {
        await using var contexto = Contexto(_tce.Id);
        await contexto.Database.MigrateAsync();
        contexto.Tenants.AddRange(_tce, _otro);
        var rol = await contexto.Roles.Where(r => r.Name == Roles.Administrador).Select(r => r.Id).SingleAsync();
        Cuenta(contexto, _usuario, _tce.Id, rol);
        Cuenta(contexto, _ajeno, _otro.Id, rol);
        await contexto.SaveChangesAsync();

        var propia = new Empresa("Cliente empresarial", "B10380186");
        var centro = new Centro(propia.Id, propia.Id, "Teruel");
        _tipo.EstablecerGrupo(GrupoTipoDocumento.FormacionPrl);
        contexto.AddRange(propia, centro, _tipo);
        // La prueba baja a un esquema anterior a ViaDeAltaCentro.
        contexto.Entry(centro).Property(c => c.ViaAlta).CurrentValue = null;
        await contexto.SaveChangesAsync();
        _requisitos = PlantillaRequisitos.ParaCentro(centro.Id);
        _requisitos.AnadirRequisito(_tipo, null, new AtributosRequisito(OrigenRequisito.PropioTenant,
            ModoVigenciaRequisito.LaPoneElDocumento, null, null, true, "Firmado", DestinatarioRequisito.Todos,
            TiposContratacion.Todos, [], AmbitoDocumentoRequisito.EspecificoCentro));
        _plantilla = new(OrigenPlantilla.Externa, "Declaración", AmbitoAplicacion.Trabajador, FormatoOrigenPlantilla.PdfVisual,
            _tipo.Id, centroId: centro.Id, clienteId: propia.Id);
        contexto.AddRange(_requisitos, _plantilla);
        await contexto.SaveChangesAsync();
        _version = new(_plantilla.Id, 1, $"{_tce.Id:N}/original.pdf", new string('a', 64));
        var nombre = new PlantillaElemento(_version.Id, TipoElementoPlantilla.Texto, 1, 15, 15, 100, 15, "Nombre",
            FuenteDatoPlantilla.TrabajadorNombreCompleto);
        _columna = nombre.Id;
        var firma = new PlantillaElemento(_version.Id, TipoElementoPlantilla.Firma, 1, 200, 200, 100, 25, "Firma",
            rolFirmante: RolFirmantePlantilla.Trabajador);
        _firma = firma.Id;
        _version.EstablecerElementos([nombre, firma]);
        _version.Confirmar(_usuario, _ahora);
        contexto.Add(_version);
        await contexto.SaveChangesAsync();
        _plantilla.EstablecerVersionActual(_version.Id);
        await contexto.SaveChangesAsync();
    }

    public Task DisposeAsync() => BaseDatosPostgresDePruebas.EliminarAsync(_cadena);

    private PublicacionFormularioCentro Nueva(string idioma) =>
        PublicacionFormularioCentro.Publicar(_requisitos, _requisitos.Requisitos.Single().Id, _tipo, _plantilla,
            _version, idioma, [], [_columna], 5, 25, _usuario, _ahora);

    [Fact]
    public async Task Preparacion_sin_contratos_distingue_formulario_obsoleto_y_revalida_la_cartera()
    {
        await using var propietario = Contexto(_tce.Id);
        propietario.Add(Nueva("es"));
        await propietario.SaveChangesAsync();

        var centro = _requisitos.CentroId!.Value;
        await using var db = Contexto(_tce.Id, _usuario);
        var usuario = new CurrentUserServiceFalso(_usuario, Roles.Administrador, tenantOrigenId: _tce.Id);
        var tenant = new TenantActualAmbiental { TenantId = _tce.Id };
        var servicios = new ServiceCollection();
        servicios.AddLogging();
        servicios.AddSingleton(db);
        servicios.AddIdentityCore<ApplicationUser>().AddRoles<IdentityRole<Guid>>().AddEntityFrameworkStores<CaeManagerDbContext>();
        await using var proveedor = servicios.BuildServiceProvider();
        using var ambito = proveedor.CreateScope();
        var directorio = new DirectorioUsuariosTenant(ambito.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>(),
            db, tenant, new PuertaAccesoDatos(), db, usuario);
        var matrices = new MatricesConcurrenciaCentro(db);
        var lector = new LectorPreparacionCentro(db, new PlanificacionCentro(db), matrices, new PublicacionesFormularioCentro(db), directorio);
        Task<PreparacionCentroDto?> Leer(IAlcanceDatosService? alcance = null, IInvalidadorAlcance? invalidar = null,
            bool linea = true, bool validar = true) =>
            new ObtenerPreparacionCentroQueryHandler(lector, db, matrices, alcance ?? new AlcanceDatosServiceFalso(),
                new PermisosPreparacion(validar), tenant, usuario, new Linea(linea), invalidar ?? new InvalidadorAlcanceInerte())
                .Handle(new(centro), default);

        (await Leer()).Should().Be(new PreparacionCentroDto(1, 0, 0, 1, 0, 0, false, 0, false));
        (await Leer(validar: false))!.ReglasDocumentalesConfiguradas.Should().BeNull();
        (await Leer(linea: false)).Should().BeNull();
        (await Leer(new AlcanceDatosServiceFalso(clienteIds: []))).Should().BeNull();
        var visibles = new List<Guid> { centro };
        (await Leer(new AlcanceDatosServiceFalso(centroIds: visibles), new RevocarAlReleer(visibles))).Should().BeNull();
        visibles.Should().BeEmpty();

        var cuenta = Guid.NewGuid();
        var rol = await propietario.Roles.Where(r => r.Name == Roles.ControlAcceso).Select(r => r.Id).SingleAsync();
        Cuenta(propietario, cuenta, _tce.Id, rol);
        propietario.UsuariosControlAccesoCentro.Add(new UsuarioControlAccesoCentro(cuenta, centro));
        await propietario.SaveChangesAsync();
        (await Leer())!.HayCuentaActivaDePorteria.Should().BeTrue();
        propietario.UserRoles.Remove(await propietario.UserRoles.SingleAsync(r => r.UserId == cuenta && r.RoleId == rol));
        await propietario.SaveChangesAsync();
        (await Leer())!.HayCuentaActivaDePorteria.Should().BeFalse();

        var origen = await propietario.PlantillasRequisitos.Include(p => p.Requisitos).SingleAsync();
        origen.RetirarRequisito(origen.Requisitos.Single().Id);
        await propietario.SaveChangesAsync();
        (await Leer()).Should().Be(new PreparacionCentroDto(0, 0, 0, 0, 1, 0, false, 0, false));
    }

    private sealed class PermisosPreparacion(bool validar) : IAutorizacionInbound
    {
        public Task<bool> TieneAsync(CapacidadInbound capacidad, CancellationToken cancellationToken) =>
            Task.FromResult(validar || capacidad != CapacidadInbound.ValidarInbound);
    }

    [Fact]
    public async Task La_publicacion_es_del_Tenant_TCE_y_el_runtime_no_puede_borrar_editar_o_suplantar_al_actor()
    {
        await using var propietario = Contexto(_tce.Id);
        propietario.Add(Nueva("es"));
        await propietario.SaveChangesAsync();
        await using var lector = Contexto(_tce.Id, _usuario);
        var fila = await lector.PublicacionesFormularioCentro.AsNoTracking().SingleAsync();
        fila.SigueVigente(_requisitos, _tipo, _plantilla, _version).Should().BeTrue();
        await using var ajeno = Contexto(_otro.Id, _ajeno);
        (await ajeno.PublicacionesFormularioCentro.IgnoreQueryFilters().CountAsync()).Should().Be(0);
        foreach (var sql in new[]
        {
            "DELETE FROM public.\"PublicacionesFormularioCentro\"",
            "UPDATE public.\"PublicacionesFormularioCentro\" SET \"Idioma\" = 'ca'",
            $"UPDATE public.\"PublicacionesFormularioCentro\" SET \"RetiradaEnUtc\" = now(), \"RetiradaPorUsuarioId\" = '{_ajeno}'"
        })
        {
            var error = await Assert.ThrowsAsync<PostgresException>(() => lector.Database.ExecuteSqlRawAsync(sql));
            error.SqlState.Should().Be(PostgresErrorCodes.InsufficientPrivilege);
        }
        var falsa = Nueva("fr");
        lector.Add(falsa);
        lector.Entry(falsa).Property(p => p.PublicadaPorUsuarioId).CurrentValue = _ajeno;
        var fallo = await Assert.ThrowsAsync<DbUpdateException>(() => lector.SaveChangesAsync());
        fallo.InnerException.Should().BeOfType<PostgresException>().Which.SqlState.Should().Be(PostgresErrorCodes.InsufficientPrivilege);
    }

    [Fact]
    public async Task Publicar_y_retirar_exige_cartera_linea_y_version_y_no_retira_la_reedicion()
    {
        await using var contexto = Contexto(_tce.Id, _usuario);
        var repo = new PublicacionesFormularioCentro(contexto);
        var puerta = new AutorizacionInboundQuePermite();
        var usuario = new CurrentUserServiceFalso(_usuario, Roles.Administrador, tenantOrigenId: _tce.Id);
        var alcance = new AlcanceDatosServiceFalso();
        var invalidar = new InvalidadorAlcanceInerte();
        var transaccion = new TransaccionDeComando(contexto);
        var centro = _requisitos.CentroId!.Value;
        var comando = new PublicarFormularioCentroCommand(centro, _requisitos.Requisitos.Single().Id, _version.Id,
            _requisitos.Version, "es", [], [_columna], 5, 25);
        PublicarFormularioCentroCommandHandler Publicar(bool vigente = true, IAlcanceDatosService? cartera = null) =>
            new(puerta, repo, cartera ?? alcance, invalidar, usuario, new Linea(vigente), transaccion, TimeProvider.System);
        var retirar = new RetirarFormularioCentroCommandHandler(puerta, repo, alcance, invalidar, usuario,
            new Linea(true), transaccion, TimeProvider.System);
        (await Publicar(false).Handle(comando, default)).Error.Should().Be(FormularioCentroErrores.NoDisponible);
        (await Publicar(cartera: new AlcanceDatosServiceFalso(clienteIds: [])).Handle(comando, default))
            .Error.Should().Be(FormularioCentroErrores.NoDisponible);
        (await Publicar(cartera: new AlcanceDatosServiceFalso(centroIds: [])).Handle(comando, default))
            .Error.Should().Be(FormularioCentroErrores.NoDisponible);
        var visibles = new List<Guid> { centro };
        var pierdeCentro = new PublicarFormularioCentroCommandHandler(puerta, repo,
            new AlcanceDatosServiceFalso(centroIds: visibles), new RevocarAlReleer(visibles), usuario,
            new Linea(true), transaccion, TimeProvider.System);
        (await pierdeCentro.Handle(comando, default)).Error.Should().Be(FormularioCentroErrores.NoDisponible);
        visibles.Should().BeEmpty();
        foreach (var version in new[] { Guid.Empty, Guid.NewGuid() })
            (await Publicar().Handle(comando with { VersionRequisitos = version }, default)).EsFallido.Should().BeTrue();
        await using (var origen = Contexto(_tce.Id))
        {
            var versiones = origen.PlantillasDocumentoVersion.Where(v => v.Id == _version.Id);
            await versiones.ExecuteUpdateAsync(s => s.SetProperty(v => v.ArchivoOriginalUrl, $"{_otro.Id:N}/original.pdf"));
            (await Publicar().Handle(comando, default)).Error.Should().Be(FormularioCentroErrores.NoDisponible);
            await versiones.ExecuteUpdateAsync(s => s.SetProperty(v => v.ArchivoOriginalUrl, _version.ArchivoOriginalUrl));
        }
        (await contexto.PublicacionesFormularioCentro.CountAsync()).Should().Be(0);
        var primera = await Publicar().Handle(comando, default);
        primera.EsExitoso.Should().BeTrue();
        (await Publicar().Handle(comando, default)).EsFallido.Should().BeTrue();
        var orden = new RetirarFormularioCentroCommand(centro, primera.Valor);
        (await retirar.Handle(orden, default)).EsExitoso.Should().BeTrue();
        var segunda = await Publicar().Handle(comando, default);
        segunda.EsExitoso.Should().BeTrue();
        (await retirar.Handle(orden, default)).Error.Should().Be(FormularioCentroErrores.NoDisponible);
        var filas = await contexto.PublicacionesFormularioCentro.AsNoTracking().ToListAsync();
        filas.Single(p => p.RetiradaPorUsuarioId == _usuario).Id.Should().Be(primera.Valor);
        filas.Single(p => p.RetiradaEnUtc == null).Id.Should().Be(segunda.Valor);
        filas.Should().OnlyContain(p => p.PublicadaPorUsuarioId == _usuario);
        (await contexto.RegistrosAuditoria.CountAsync(r => r.EntidadId == primera.Valor)).Should().Be(2);
        (await contexto.RegistrosAuditoria.CountAsync(r => r.EntidadId == segunda.Valor)).Should().Be(1);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Formulario_revocado_despues_del_guardado_revierte_la_transaccion(bool retiro)
    {
        await using var db = Contexto(_tce.Id, _usuario);
        var centro = _requisitos.CentroId!.Value;
        var centros = new List<Guid> { centro };
        var alcance = new AlcanceDatosServiceFalso(centroIds: centros);
        var usuario = new CurrentUserServiceFalso(_usuario, Roles.Administrador, tenantOrigenId: _tce.Id);
        var repo = new PublicacionesFormularioCentro(db);
        var puerta = new AutorizacionInboundQuePermite();
        var invalidar = new InvalidadorAlcanceInerte();
        var tx = new TransaccionDeComando(db);
        var publicar = new PublicarFormularioCentroCommandHandler(puerta, repo, alcance, invalidar, usuario,
            new Linea(true), tx, TimeProvider.System);
        var comando = new PublicarFormularioCentroCommand(centro, _requisitos.Requisitos.Single().Id, _version.Id,
            _requisitos.Version, "es", [], [_columna], 5, 25);
        var id = retiro ? (await publicar.Handle(comando, default)).Valor : Guid.Empty;
        var retirar = new RetirarFormularioCentroCommandHandler(puerta, repo, alcance, invalidar, usuario,
            new Linea(true), tx, TimeProvider.System);
        var guardado = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var continuar = new ManualResetEventSlim();
        db.SavedChanges += (_, _) =>
        {
            guardado.TrySetResult();
            continuar.Wait(TimeSpan.FromSeconds(30)).Should().BeTrue();
        };
        var pendiente = Task.Run(() => retiro ? retirar.Handle(new(centro, id), default) : publicar.Handle(comando, default));
        await Task.WhenAny(pendiente, guardado.Task).WaitAsync(TimeSpan.FromSeconds(30));
        centros.Clear();
        continuar.Set();
        (await pendiente).Error.Should().Be(FormularioCentroErrores.NoDisponible);
        guardado.Task.IsCompleted.Should().BeTrue();
        await using var control = Contexto(_tce.Id, _usuario);
        (await control.PublicacionesFormularioCentro.CountAsync(p => p.RetiradaEnUtc == null)).Should().Be(retiro ? 1 : 0);
    }

    private sealed class RevocarAlReleer(List<Guid> centros, int lectura = 2) : IInvalidadorAlcance
    {
        private int _lecturas;
        public void Invalidar()
        {
            if (++_lecturas == lectura)
                centros.Clear();
        }
    }

    private sealed class Linea(bool vigente) : ISender
    {
        public Task<T> Send<T>(IRequest<T> request, CancellationToken cancellationToken = default) =>
            request is LineaInboundVigenteQuery ? Task.FromResult((T)(object)vigente) : throw new NotSupportedException();

        public Task Send<T>(T request, CancellationToken cancellationToken = default) where T : IRequest => throw new NotSupportedException();
        public Task<object?> Send(object request, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public IAsyncEnumerable<T> CreateStream<T>(IStreamRequest<T> request, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public IAsyncEnumerable<object?> CreateStream(object request, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }

    [Fact]
    public async Task Hay_una_sola_edicion_activa_por_idioma_y_retirar_conserva_el_historial()
    {
        await using var contexto = Contexto(_tce.Id);
        var previa = Nueva("es-ES");
        contexto.AddRange(previa, Nueva("ca"));
        await contexto.SaveChangesAsync();
        await using (var otra = Contexto(_tce.Id))
        {
            otra.Add(Nueva("es-es"));
            var conflicto = await Assert.ThrowsAsync<DbUpdateException>(() => otra.SaveChangesAsync());
            conflicto.InnerException.Should().BeOfType<PostgresException>().Which.SqlState.Should().Be(PostgresErrorCodes.UniqueViolation);
        }
        previa.Retirar(_usuario, _ahora.AddSeconds(1));
        await contexto.SaveChangesAsync();
        contexto.Add(Nueva("es-es"));
        await contexto.SaveChangesAsync();
        (await contexto.PublicacionesFormularioCentro.CountAsync()).Should().Be(3);
        (await contexto.PublicacionesFormularioCentro.CountAsync(p => p.RetiradaEnUtc == null)).Should().Be(2);
        foreach (var sql in new[]
        {
            "DELETE FROM public.\"PublicacionesFormularioCentro\"",
            "UPDATE public.\"PublicacionesFormularioCentro\" SET \"RetiradaEnUtc\" = NULL, \"RetiradaPorUsuarioId\" = NULL",
            "UPDATE public.\"PublicacionesFormularioCentro\" SET \"Idioma\" = 'fr'"
        })
        {
            var error = await Assert.ThrowsAsync<PostgresException>(() => contexto.Database.ExecuteSqlRawAsync(sql));
            error.SqlState.Should().Be(PostgresErrorCodes.CheckViolation);
        }
    }

    [Fact]
    public async Task La_base_rechaza_las_firmas_abiertas_los_campos_repetidos_y_las_tablas_en_AcroForm()
    {
        foreach (var ids in new[] { new[] { _firma }, new[] { _columna, _columna }, new[] { Guid.NewGuid() } })
        {
            await using var contexto = Contexto(_tce.Id);
            var entrada = contexto.Add(Nueva("es"));
            entrada.Property(p => p.CamposAbiertos).CurrentValue = ids;
            var error = await Assert.ThrowsAsync<DbUpdateException>(() => contexto.SaveChangesAsync());
            error.InnerException.Should().BeOfType<PostgresException>().Which.SqlState.Should().Be(PostgresErrorCodes.CheckViolation);
        }
        await using var otro = Contexto(_tce.Id);
        await otro.PlantillasDocumento.Where(p => p.Id == _plantilla.Id)
            .ExecuteUpdateAsync(s => s.SetProperty(p => p.FormatoOrigen, FormatoOrigenPlantilla.PdfConCampos));
        otro.Add(Nueva("es"));
        var invalida = await Assert.ThrowsAsync<DbUpdateException>(() => otro.SaveChangesAsync());
        invalida.InnerException.Should().BeOfType<PostgresException>().Which.SqlState.Should().Be(PostgresErrorCodes.CheckViolation);
    }

    internal CaeManagerDbContext ContextoDePublicacion() => Contexto(_tce.Id);
    internal void PrepararPublicacion(CaeManagerDbContext contexto) => contexto.Add(Nueva("es"));

    private static void Cuenta(CaeManagerDbContext contexto, Guid id, Guid tenantId, Guid rolId)
    {
        contexto.Users.Add(new ApplicationUser
        {
            Id = id,
            TenantId = tenantId,
            UserName = $"{id:N}@caemanager.local",
            NormalizedUserName = $"{id:N}@CAEMANAGER.LOCAL",
            Email = $"{id:N}@caemanager.local",
            NormalizedEmail = $"{id:N}@CAEMANAGER.LOCAL",
            NombreCompleto = "Usuario",
            EmailConfirmed = true,
            SecurityStamp = Guid.NewGuid().ToString(),
            ConcurrencyStamp = Guid.NewGuid().ToString()
        });
        contexto.UserRoles.Add(new IdentityUserRole<Guid> { UserId = id, RoleId = rolId });
    }

    // Sin usuario: identidad propietaria (siembra). Con usuario: cae_app_runtime con contexto firmado.
    private CaeManagerDbContext Contexto(Guid tenantId, Guid? usuario = null)
    {
        ICurrentUserService? usuarioActual = usuario is { } id ? new CurrentUserServiceFalso(id, Roles.Administrador, tenantOrigenId: tenantId) : null;
        var tenant = new TenantActualAmbiental { TenantId = tenantId };
        var opciones = new DbContextOptionsBuilder<CaeManagerDbContext>().UseNpgsql(
            usuarioActual is null ? _cadena : BaseDatosPostgresDePruebas.CadenaComoRuntime(_cadena),
            n => n.MigrationsAssembly("CaeManager.Migrations.PostgreSQL"));
        if (usuario is { } actor)
            opciones.AddInterceptors(new AuditoriaInterceptor(new ActorAuditoriaFijoFalso(ActorAuditoria.Normal(actor))));
        opciones.AddInterceptors(new TenantSelladoInterceptor(tenant));
        if (usuarioActual is not null)
            opciones.AddInterceptors(new TenantRlsConnectionInterceptor(tenant, new SinTenantSeleccionado(),
                usuarioActual, BaseDatosPostgresDePruebas.FirmanteContextoRls),
                new ConcurrenciaOptimistaInterceptor());
        return new(opciones.Options, new EphemeralDataProtectionProvider(), tenant);
    }

    private sealed class SinTenantSeleccionado : IClienteActivoSeleccionado
    {
        public Guid? TenantIdSeleccionado => null;
        public Guid? AsignacionOperacionIdSeleccionada => null;
        public Guid? SesionPrivilegiadaIdSeleccionada => null;
    }
}
