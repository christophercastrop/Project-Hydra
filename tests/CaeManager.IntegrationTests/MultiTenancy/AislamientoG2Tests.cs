using CaeManager.Application.Common;
using CaeManager.Application.Plataforma;
using CaeManager.Domain.Centros;
using CaeManager.Domain.Common;
using CaeManager.Domain.Configuracion;
using CaeManager.Domain.Contactos;
using CaeManager.Domain.Documentos;
using CaeManager.Domain.Empresas;
using CaeManager.Domain.Subcontratas;
using CaeManager.Domain.Tenants;
using CaeManager.Domain.Trabajadores;
using CaeManager.Domain.Vehiculos;
using CaeManager.Infrastructure.Autorizacion;
using CaeManager.Infrastructure.Identity;
using CaeManager.Infrastructure.MultiTenancy;
using CaeManager.Infrastructure.Persistence;
using CaeManager.Infrastructure.Persistence.Interceptors;
using FluentAssertions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace CaeManager.IntegrationTests.MultiTenancy;

public sealed class BaseAislamientoG2 : IAsyncLifetime
{
    internal string Cadena { get; } = BaseDatosPostgresDePruebas.CadenaConexionUnica();
    public Task InitializeAsync() => BaseDatosPostgresDePruebas.MigrarAsync(Cadena);
    public Task DisposeAsync() => BaseDatosPostgresDePruebas.EliminarAsync(Cadena);
}

/// <summary>
/// Una base por clase y dos Tenants propietarios nuevos por caso. Solo la siembra usa la conexión
/// propietaria de la base. También las relecturas usan el rol de la aplicación y su contexto RLS.
/// </summary>
public partial class AislamientoG2Tests(BaseAislamientoG2 baseDatos) : IClassFixture<BaseAislamientoG2>, IAsyncLifetime
{
    private readonly EphemeralDataProtectionProvider _proteccion = new();
    private Datos _propios = null!;
    private Datos _ajenos = null!;

    private sealed record Datos(
        Guid TenantId, Guid UsuarioId, Empresa Empresa, Trabajador Trabajador, Vehiculo Vehiculo, ContactoAgenda Contacto,
        DelegacionEmpresa Delegacion, OficioEmpresa Oficio, Documento Documento, Documento Entrega, string Sello, string Nif,
        Centro Centro, Empresa EmpresaSubcontratada, DeteccionTrabajador Deteccion);

    public async Task InitializeAsync()
    {
        _propios = await SembrarAsync("Norte", "12345678Z");
        _ajenos = await SembrarAsync("Sur", "77189989B");
    }

    public Task DisposeAsync() => Task.CompletedTask;

    private async Task<Datos> SembrarAsync(string zona, string nif)
    {
        var tenant = new Tenant($"Tenant propietario {zona}");
        var actual = new TenantActualAmbiental { TenantId = tenant.Id };
        var opciones = new DbContextOptionsBuilder<CaeManagerDbContext>()
            .UseNpgsql(baseDatos.Cadena)
            .AddInterceptors(new TenantSelladoInterceptor(actual)).Options;
        await using var db = new CaeManagerDbContext(opciones, _proteccion, actual);
        db.Tenants.Add(tenant);
        await db.SaveChangesAsync();

        var empresa = new Empresa($"Montajes {zona}", "B10380194");
        var tipo = new TipoDocumento("Certificado de empresa", 12, true, 1, AmbitoAplicacion.Empresa);
        var epi = new TipoDocumento("Entrega de EPI", 12, true, 95, AmbitoAplicacion.Trabajador);
        var destinataria = Empresa.CrearComoCliente($"Servicios {zona}", "B10380186", false, null, null);
        var subcontratada = Empresa.CrearComoSubcontrata($"Instalaciones {zona}", null, NivelServicioSubcontrata.Gestionada.ToString());
        subcontratada.FijarNotaInterna($"Nota de instalaciones {zona}");
        var tipoListado = new TipoDocumento("Listado de personal", 12, true, 2, AmbitoAplicacion.Empresa);
        db.AddRange(empresa, tipo, epi, tipoListado, new ParametroSistema(30, 15), destinataria, subcontratada);
        await db.SaveChangesAsync();

        var trabajador = Trabajador.DeEmpresa(empresa.Id, "Ana", zona, nif);
        var centro = new Centro(destinataria.Id, empresa.Id, $"Fábrica {zona}");
        db.Centros.Add(centro);
        trabajador.FijarNotaInterna($"Nota {zona}");
        var vehiculo = Vehiculo.DeEmpresa(empresa.Id, "Camión", "Modelo inicial", "1234BCF");
        var contacto = ContactoAgenda.DeEmpresa(empresa.Id, "Ana", $"{zona}@ejemplo.test");
        var delegacion = new DelegacionEmpresa(empresa.Id, $"Oficina {zona}");
        var oficio = new OficioEmpresa(empresa.Id, $"Montaje {zona}");
        var documento = Documento.DeEmpresa(empresa.Id, tipo.Id, DiaDeNegocio.Hoy(), VigenciaDocumento.NoCaduca);
        var sello = $"sellos/{empresa.Id}.png";
        var ahora = DateTime.UtcNow;
        db.AddRange(trabajador, vehiculo, contacto, delegacion, oficio, documento, new SelloEmpresa(empresa.Id, sello, ahora));
        await db.SaveChangesAsync();

        var entrega = Documento.DeTrabajador(trabajador.Id, epi.Id, DiaDeNegocio.Hoy(), VigenciaDocumento.NoCaduca);
        var listado = Documento.DeEmpresa(empresa.Id, tipoListado.Id, DiaDeNegocio.Hoy(), VigenciaDocumento.NoCaduca, "original.pdf");
        var deteccion = DeteccionTrabajador.Nuevo(listado.Id, empresa.Id, "Paula", zona, "99999999R");
        db.Documentos.AddRange(entrega, listado);
        db.DeteccionesTrabajador.Add(deteccion);
        db.VerificacionesDocumentoOficial.Add(new VerificacionDocumentoOficial(
            documento.Id, PerfilDocumentoOficial.CorrienteTgss, NivelConfianzaDocumental.FirmaValidaSinRevocacion,
            $"CSV-{zona}", null, null, null, null, ResultadoCotejoDocumentoOficial.Coincide,
            DecisionValidacionOficial.AutoValidado, "", [1, 2, 3]));
        db.FirmasDigitalesDocumento.Add(new FirmaDigitalDocumento(
            documento.Id, 0, EstadoFirmaPdf.Valida, true, ComprobacionRevocacion.EmbebidaLtv,
            "Emisor", "SN-1", false, zona, nif, ahora, true, true, null));
        db.FirmasEnCampoDocumento.Add(new FirmaEnCampoDocumento(
            documento.Id, Guid.NewGuid(), zona, Roles.GestorCae, ahora, null,
            new string('a', FirmaEnCampoDocumento.LongitudHashSha256)));
        await db.SaveChangesAsync();
        return new(tenant.Id, Guid.NewGuid(), empresa, trabajador, vehiculo, contacto, delegacion, oficio, documento, entrega, sello, nif,
            centro, subcontratada, deteccion);
    }

    private sealed class SinSeleccion : IClienteActivoSeleccionado
    {
        public Guid? TenantIdSeleccionado => null;
        public Guid? AsignacionOperacionIdSeleccionada => null;
        public Guid? SesionPrivilegiadaIdSeleccionada => null;
    }

    private sealed class SinSesionPrivilegiada : ISesionPrivilegiadaActual
    {
        public Task<SesionPrivilegiadaActiva?> ObtenerAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<SesionPrivilegiadaActiva?>(null);

        public Task<SesionPrivilegiadaActiva?> RevalidarAsync(CancellationToken cancellationToken = default) =>
            ObtenerAsync(cancellationToken);
    }

    private sealed record Sesion(CaeManagerDbContext Db, AlcanceDatosService Alcance, CurrentUserServiceFalso Usuario,
        PoliticaNotaInterna Notas)
        : IAsyncDisposable
    {
        public ValueTask DisposeAsync() => Db.DisposeAsync();
    }

    private Sesion Abrir(Datos datos)
    {
        var actual = new TenantActualAmbiental { TenantId = datos.TenantId };
        var usuario = new CurrentUserServiceFalso(datos.UsuarioId, Roles.Administrador, tenantOrigenId: datos.TenantId);
        var opciones = new DbContextOptionsBuilder<CaeManagerDbContext>()
            .UseNpgsql(BaseDatosPostgresDePruebas.CadenaComoRuntime(baseDatos.Cadena))
            .AddInterceptors(new TenantSelladoInterceptor(actual), new ConcurrenciaOptimistaInterceptor(),
                new TenantRlsConnectionInterceptor(actual, new SinSeleccion(), usuario, BaseDatosPostgresDePruebas.FirmanteContextoRls))
            .Options;
        var db = new CaeManagerDbContext(opciones, _proteccion, actual);
        var sesion = new SinSesionPrivilegiada();
        return new(db, new AlcanceDatosService(db, usuario, actual, sesion), usuario, new PoliticaNotaInterna(usuario, sesion, actual));
    }

    private async Task ComprobarRlsAsync<T>(Sesion sesion, Func<Datos, T> fila) where T : EntidadConTenant
    {
        var identidad = await sesion.Db.Database.SqlQueryRaw<string>("SELECT current_user AS \"Value\"").SingleAsync();
        identidad.Should().Be("cae_app_runtime");
        var propio = fila(_propios).Id;
        var ajeno = fila(_ajenos).Id;
        // Sin el filtro de EF, la conexión de la aplicación sigue viendo solo su fila.
        var visibles = await sesion.Db.Set<T>().IgnoreQueryFilters()
            .Where(x => x.Id == propio || x.Id == ajeno).Select(x => x.Id).ToListAsync();
        visibles.Should().Equal(propio);
        await using var otra = Abrir(_ajenos);
        var delOtro = await otra.Db.Set<T>().IgnoreQueryFilters()
            .Where(x => x.Id == propio || x.Id == ajeno).Select(x => x.Id).ToListAsync();
        delOtro.Should().Equal(ajeno);
    }

    private async Task<T> ReleerAsync<T>(Datos datos, Func<Datos, T> fila) where T : EntidadConTenant
    {
        await using var sesion = Abrir(datos);
        var id = fila(datos).Id;
        // Incluye las bajas lógicas para distinguirlas de una fila inaccesible.
        return await sesion.Db.Set<T>().IgnoreQueryFilters().AsNoTracking().SingleAsync(x => x.Id == id);
    }

    private async Task ComprobarEscrituraAsync<T>(
        Func<Datos, T> fila, Func<Sesion, Datos, Task<Result>> ejecutar, string codigo, Action<T> comprobar)
        where T : EntidadConTenant
    {
        var antes = await ReleerAsync(_ajenos, fila);
        await using (var sesion = Abrir(_propios))
        {
            await ComprobarRlsAsync(sesion, fila);
            var rechazo = await ejecutar(sesion, _ajenos);
            rechazo.EsFallido.Should().BeTrue();
            rechazo.Error.Codigo.Should().Be(codigo);
        }

        var despues = await ReleerAsync(_ajenos, fila);
        despues.Should().BeEquivalentTo(antes, opciones => opciones.ComparingByMembers<T>());

        await using (var sesion = Abrir(_propios))
        {
            var control = await ejecutar(sesion, _propios);
            control.EsExitoso.Should().BeTrue();
        }
        comprobar(await ReleerAsync(_propios, fila));
    }
}
