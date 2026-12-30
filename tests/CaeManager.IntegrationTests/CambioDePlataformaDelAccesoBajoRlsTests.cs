using CaeManager.Application.Common;
using CaeManager.Application.Documentos.Acreditacion;
using CaeManager.Domain.Asignaciones;
using CaeManager.Domain.Auditoria;
using CaeManager.Domain.Centros;
using CaeManager.Domain.Common;
using CaeManager.Domain.Documentos;
using CaeManager.Domain.Empresas;
using CaeManager.Domain.Integraciones;
using CaeManager.Domain.Plantillas;
using CaeManager.Domain.Tenants;
using CaeManager.Domain.Trabajadores;
using CaeManager.Infrastructure.Auditing;
using CaeManager.Infrastructure.MultiTenancy;
using CaeManager.Infrastructure.Persistence;
using CaeManager.Infrastructure.Persistence.Interceptors;
using CaeManager.Infrastructure.Persistence.Repositories;
using FluentAssertions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace CaeManager.IntegrationTests;

/// <summary>
/// Cambio de Plataforma CAE de un acceso, con el repositorio real y como <c>cae_app_runtime</c>: vuelve a
/// «Pendiente de subir» lo anotado de ese acceso sobre Documentos sin sustituir, del Tenant de la sesión,
/// y la auditoría conserva el estado que tenía cada fila.
/// </summary>
public class CambioDePlataformaDelAccesoBajoRlsTests : IAsyncLifetime
{
    private readonly string _cadenaConexion = BaseDatosPostgresDePruebas.CadenaConexionUnica();
    private readonly Guid _gestorCae = Guid.NewGuid();
    private Guid _tenant;
    private Guid _tenantAjeno;
    private Sembrado _propio = null!;
    private Sembrado _ajeno = null!;

    private sealed record Sembrado(Guid Acceso, Guid OtroAcceso, Guid Subida, Guid Sustituida, Guid DelOtroAcceso);

    public async Task InitializeAsync()
    {
        await using var propietario = ContextoPropietario();
        await propietario.Database.MigrateAsync();

        var tenant = new Tenant("Tenant propietario de la sesión");
        var ajeno = new Tenant("Tenant propietario ajeno");
        propietario.Tenants.AddRange(tenant, ajeno);
        await propietario.SaveChangesAsync();
        (_tenant, _tenantAjeno) = (tenant.Id, ajeno.Id);

        using (AmbitoTenantExplicito.Establecer(_tenant))
            _propio = await SembrarAsync(propietario);
        using (AmbitoTenantExplicito.Establecer(_tenantAjeno))
            _ajeno = await SembrarAsync(propietario);
    }

    public Task DisposeAsync() => BaseDatosPostgresDePruebas.EliminarAsync(_cadenaConexion);

    [Fact]
    public async Task Vuelve_a_pendiente_solo_lo_vigente_de_ese_acceso_y_la_auditoria_guarda_el_estado_anterior()
    {
        await using (var runtime = ContextoRuntime())
        {
            // Sin el filtro de EF, lo único que oculta las filas del otro Tenant es RLS.
            (await runtime.AcreditacionesDocumentoPlataforma.IgnoreQueryFilters().AnyAsync(a => a.Id == _ajeno.Subida))
                .Should().BeFalse();

            var servicio = new AcreditacionesDelCanalService(runtime, new AcreditacionDocumentoPlataformaRepository(runtime));
            (await servicio.ContarQueVolverianAPendienteAsync([_propio.Acceso, _ajeno.Acceso], CancellationToken.None))
                .Should().BeEquivalentTo(new Dictionary<Guid, int> { [_propio.Acceso] = 1 });

            await servicio.ReiniciarPorCambioDePlataformaAsync(_propio.Acceso, CancellationToken.None);
            await servicio.ReiniciarPorCambioDePlataformaAsync(_ajeno.Acceso, CancellationToken.None);
            await runtime.SaveChangesAsync();
        }

        await using var lectura = ContextoPropietario();
        var estados = await lectura.AcreditacionesDocumentoPlataforma.IgnoreQueryFilters()
            .ToDictionaryAsync(a => a.Id, a => a.Estado);
        estados[_propio.Subida].Should().Be(EstadoAcreditacion.PendienteDeSubir);
        estados[_propio.Sustituida].Should().Be(EstadoAcreditacion.Subida);
        estados[_propio.DelOtroAcceso].Should().Be(EstadoAcreditacion.Subida);
        estados[_ajeno.Subida].Should().Be(EstadoAcreditacion.Subida);

        var fila = (await lectura.RegistrosAuditoria.IgnoreQueryFilters()
                .Where(r => r.Accion == RegistroAuditoria.AccionPlataformaCambiada).ToListAsync())
            .Should().ContainSingle().Subject;
        fila.EntidadId.Should().Be(_propio.Subida);
        fila.DatosAntes.Should().Contain($"\"{nameof(AcreditacionDocumentoPlataforma.Estado)}\":{(int)EstadoAcreditacion.Subida}");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task El_conector_no_recibe_un_especifico_aunque_exista_su_acreditacion(bool porCentro)
    {
        Guid acreditacionId;
        using (AmbitoTenantExplicito.Establecer(_tenant))
        {
            await using var contexto = ContextoPropietario();
            await Inbound.AutorizacionesLectura.LecturaInboundBajoRuntimeTests.AdmitirEspecificosEnPruebaAsync(contexto);
            var general = await contexto.Documentos.SingleAsync(d => d.Id == contexto.AcreditacionesDocumentoPlataforma
                .Where(a => a.Id == _propio.Subida).Select(a => a.DocumentoId).Single());
            var especifico = Documento.DeTrabajador(general.TrabajadorId!.Value, general.TipoDocumentoId,
                general.FechaEmision, VigenciaDocumento.NoCaduca, "original.pdf",
                destinatario: new DestinatarioDocumento(_tenantAjeno, porCentro ? Guid.NewGuid() : null));
            var acreditacion = new AcreditacionDocumentoPlataforma(especifico.Id, _propio.Acceso);
            acreditacion.MarcarSubida();
            contexto.Documentos.Add(especifico);
            contexto.AcreditacionesDocumentoPlataforma.Add(acreditacion);
            await contexto.SaveChangesAsync();
            acreditacionId = acreditacion.Id;
        }

        await using var runtime = ContextoRuntime();
        var repositorio = new ConexionPlataformaCaeRepository(runtime);
        (await repositorio.ObtenerAcreditacionAsync(_propio.Subida)).Should().NotBeNull();
        (await runtime.AcreditacionesDocumentoPlataforma.AnyAsync(a => a.Id == acreditacionId)).Should().BeTrue();
        (await repositorio.ObtenerAcreditacionAsync(acreditacionId)).Should().BeNull();
    }

    [Fact]
    public async Task El_conector_puede_consultar_la_acreditacion_pero_no_recibe_archivo_sin_firma_obligatoria()
    {
        using (AmbitoTenantExplicito.Establecer(_tenant))
        {
            await using var db = ContextoPropietario();
            var documento = await db.Documentos.SingleAsync(d => d.Id == db.AcreditacionesDocumentoPlataforma
                .Where(a => a.Id == _propio.Subida).Select(a => a.DocumentoId).Single());
            documento.AdjuntarArchivo("sin-firma.pdf");
            var plantilla = new PlantillaDocumento(OrigenPlantilla.Externa, "Ficha", AmbitoAplicacion.Trabajador,
                FormatoOrigenPlantilla.PdfConCampos, documento.TipoDocumentoId);
            var version = new PlantillaDocumentoVersion(plantilla.Id, 1, "plantilla.pdf", new string('a', 64));
            db.AddRange(plantilla, version, new PlantillaElemento(version.Id, TipoElementoPlantilla.Firma, 1, 0, 0, 10, 10,
                "Firma", obligatorio: true, rolFirmante: RolFirmantePlantilla.Trabajador),
                new DocumentoGenerado(version.Id, documento.Id, "{}", _gestorCae, DateTime.UtcNow, trabajadorId: documento.TrabajadorId));
            await db.SaveChangesAsync();
        }

        await using var runtime = ContextoRuntime();
        var fila = await new ConexionPlataformaCaeRepository(runtime).ObtenerAcreditacionAsync(_propio.Subida);
        fila.Should().NotBeNull();
        fila!.ArchivoUrl.Should().BeNull();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task El_conector_solo_recibe_el_archivo_del_Cliente_empresarial_del_canal(bool mismoDestino)
    {
        using (AmbitoTenantExplicito.Establecer(_tenant))
        {
            await using var db = ContextoPropietario();
            var documento = await db.Documentos.SingleAsync(d => d.Id == db.AcreditacionesDocumentoPlataforma
                .Where(a => a.Id == _propio.Subida).Select(a => a.DocumentoId).Single());
            documento.AdjuntarArchivo("ficha.pdf");
            var centro = await db.Centros.SingleAsync();
            if (!mismoDestino)
            {
                var otro = Empresa.CrearComoCliente("Otro Cliente empresarial", "B10380194", false, null, null);
                centro = new Centro(otro.Id, centro.EmpresaId, "Otro recinto");
                db.AddRange(otro, centro);
            }

            var plantilla = new PlantillaDocumento(OrigenPlantilla.Externa, "Ficha", AmbitoAplicacion.Trabajador,
                FormatoOrigenPlantilla.PdfConCampos, documento.TipoDocumentoId, centroId: centro.Id);
            var version = new PlantillaDocumentoVersion(plantilla.Id, 1, "plantilla.pdf", new string('a', 64));
            db.AddRange(plantilla, version, new DocumentoGenerado(version.Id, documento.Id, "{}", _gestorCae,
                DateTime.UtcNow, trabajadorId: documento.TrabajadorId, centroId: centro.Id));
            await db.SaveChangesAsync();
        }

        await using var runtime = ContextoRuntime();
        var fila = await new ConexionPlataformaCaeRepository(runtime).ObtenerAcreditacionAsync(_propio.Subida);
        fila.Should().NotBeNull();
        fila!.ArchivoUrl.Should().Be(mismoDestino ? "ficha.pdf" : null);
    }

    private CaeManagerDbContext ContextoPropietario()
    {
        var porAmbito = new TenantActualPorAmbito();
        return new CaeManagerDbContext(
            new DbContextOptionsBuilder<CaeManagerDbContext>()
                .UseNpgsql(_cadenaConexion, npgsql => npgsql.MigrationsAssembly("CaeManager.Migrations.PostgreSQL"))
                .AddInterceptors(new TenantSelladoInterceptor(porAmbito))
                .Options,
            new EphemeralDataProtectionProvider(), porAmbito);
    }

    private static async Task<Sembrado> SembrarAsync(CaeManagerDbContext contexto)
    {
        var titular = Empresa.CrearComoCliente("Cliente empresarial de prueba", "B12345674", esCritico: false, notas: null, ejecutivoUsuarioId: null);
        var proveedora = new Empresa("Contratista de prueba", "B10380202");
        var centro = new Centro(titular.Id, proveedora.Id, "Almacén Sur");
        var proveedor = new ProveedorPlataformaCae($"prueba-{Guid.NewGuid():N}", "Portal de prueba");
        var acceso = CanalGestionDocumental.DePlataforma(centro.Id, "Portal", proveedor.Id, null, null, null);
        var otroAcceso = CanalGestionDocumental.DePlataforma(centro.Id, "Otro portal", proveedor.Id, null, null, null);
        var tipo = new TipoDocumento("Formación PRL", 12, aplicaVencimientoAutomatico: true, orden: 1, AmbitoAplicacion.Trabajador, RequisitoDocumental.Si);
        var trabajador = Trabajador.DeEmpresa(proveedora.Id, "Ana", "Pérez", "12345678Z");
        var hoy = DiaDeNegocio.Hoy();

        Documento NuevoDocumento() => Documento.DeTrabajador(trabajador.Id, tipo.Id, hoy, VigenciaDocumento.NoCaduca);
        AcreditacionDocumentoPlataforma Subida(Documento documento, CanalGestionDocumental canal)
        {
            var acreditacion = new AcreditacionDocumentoPlataforma(documento.Id, canal.Id);
            acreditacion.MarcarSubida();
            contexto.AcreditacionesDocumentoPlataforma.Add(acreditacion);
            return acreditacion;
        }

        var vigente = NuevoDocumento();
        var sustituido = NuevoDocumento();
        var sucesor = sustituido.NuevoDelMismoTitular(hoy, VigenciaDocumento.NoCaduca, null, null, AutorVersionDocumento.Desconocido);
        sustituido.SustituirPor(sucesor, MotivoSustitucionDocumento.Renovacion, DateTime.UtcNow);
        var enElOtro = NuevoDocumento();

        contexto.Empresas.AddRange(titular, proveedora);
        contexto.Centros.Add(centro);
        contexto.ProveedoresPlataformaCae.Add(proveedor);
        contexto.CanalesGestionDocumental.AddRange(acceso, otroAcceso);
        contexto.TiposDocumento.Add(tipo);
        contexto.Trabajadores.Add(trabajador);
        contexto.Asignaciones.Add(new Asignacion(trabajador.Id, centro.Id, hoy.AddDays(-1)));
        contexto.Documentos.AddRange(vigente, sustituido, sucesor, enElOtro);
        var a = Subida(vigente, acceso);
        var b = Subida(sustituido, acceso);
        var c = Subida(enElOtro, otroAcceso);
        await contexto.SaveChangesAsync();
        return new Sembrado(acceso.Id, otroAcceso.Id, a.Id, b.Id, c.Id);
    }

    private CaeManagerDbContext ContextoRuntime()
    {
        var peticion = new TenantActualDeLaPeticion(_tenant);
        return new CaeManagerDbContext(
            new DbContextOptionsBuilder<CaeManagerDbContext>()
                .UseNpgsql(BaseDatosPostgresDePruebas.CadenaComoRuntime(_cadenaConexion))
                .AddInterceptors(
                    new AuditoriaInterceptor(new ActorAuditoriaFijo(ActorAuditoria.Normal(_gestorCae))),
                    new TenantSelladoInterceptor(peticion),
                    new ConcurrenciaOptimistaInterceptor(),
                    new TenantRlsConnectionInterceptor(
                        peticion, new SinClienteActivo(),
                        new CurrentUserServiceFalso(_gestorCae, tenantOrigenId: _tenant),
                        BaseDatosPostgresDePruebas.FirmanteContextoRls))
                .Options,
            new EphemeralDataProtectionProvider(), peticion);
    }

    private sealed class TenantActualPorAmbito : ITenantActual
    {
        public Guid? TenantId => AmbitoTenantExplicito.TenantIdActual;
    }

    private sealed class TenantActualDeLaPeticion(Guid tenantDeLaSesion) : ITenantActual
    {
        public Guid? TenantId => AmbitoTenantExplicito.TenantIdActual ?? tenantDeLaSesion;
    }

    private sealed class SinClienteActivo : IClienteActivoSeleccionado
    {
        public Guid? TenantIdSeleccionado => null;
        public Guid? AsignacionOperacionIdSeleccionada => null;
        public Guid? SesionPrivilegiadaIdSeleccionada => null;
    }

    private sealed class ActorAuditoriaFijo(ActorAuditoria actor) : IActorAuditoria
    {
        public Task<ActorAuditoria> ObtenerAsync() => Task.FromResult(actor);

        public ActorAuditoria? ObtenerSiYaEstaResuelto() => actor;
    }
}
