using CaeManager.Application.Common;
using CaeManager.Application.Dashboard.Queries;
using CaeManager.Domain.Asignaciones;
using CaeManager.Domain.Centros;
using CaeManager.Domain.Common;
using CaeManager.Domain.Documentos;
using CaeManager.Domain.Empresas;
using CaeManager.Domain.Tenants;
using CaeManager.Domain.Trabajadores;
using CaeManager.Infrastructure.MultiTenancy;
using CaeManager.Infrastructure.Persistence;
using CaeManager.Infrastructure.Persistence.Interceptors;
using FluentAssertions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace CaeManager.IntegrationTests.Dashboard;

/// <summary>
/// Las dos lecturas de Inicio que se resuelven en la base de datos, el pulso del equipo agrupado por día peninsular y el
/// próximo vencimiento, dan contra PostgreSQL lo mismo que su regla en C#: <see cref="DiaDeNegocio.De(DateTime)"/> en las
/// medianoches de los dos cambios de hora y el desempate ordinal por nombre. Lectura como <c>cae_app_runtime</c> con los
/// interceptores de sellado y de sesión RLS de producción, y un segundo Tenant que no debe contar nunca, ni con sus
/// identificadores en el alcance (arnés de <see cref="RecuentosDeKpisDeInicioBajoRlsTests"/>).
/// </summary>
public class ConsultasLigerasDeInicioBajoRlsTests : IAsyncLifetime
{
    /// <summary>Martes 31 de marzo de 2026: la semana en curso empieza el lunes que sigue al cambio a horario de verano.</summary>
    private static readonly DateTimeOffset Ahora = new(2026, 3, 31, 10, 0, 0, TimeSpan.Zero);

    /// <summary>A cada lado de cuatro medianoches de lunes: antes y después de cada cambio de hora.</summary>
    private static readonly DateTime[] InstantesDeDentro =
    [
        Utc(2025, 10, 19, 21, 59, 59), Utc(2025, 10, 19, 22, 0, 0),
        Utc(2025, 10, 26, 22, 59, 59), Utc(2025, 10, 26, 23, 0, 0),
        Utc(2026, 3, 22, 22, 59, 59), Utc(2026, 3, 22, 23, 0, 0),
        Utc(2026, 3, 29, 21, 59, 59), Utc(2026, 3, 29, 22, 0, 0),
    ];

    private readonly string _cadenaConexion = BaseDatosPostgresDePruebas.CadenaConexionUnica();
    private CaeManagerDbContext _propietario = null!;
    private CaeManagerDbContext _runtime = null!;
    private Guid _tenant, _zoe, _alvaro, _trabajadorB;

    public async Task InitializeAsync()
    {
        var tenantPorAmbito = new TenantActualPorAmbito();
        _propietario = new CaeManagerDbContext(
            new DbContextOptionsBuilder<CaeManagerDbContext>()
                .UseNpgsql(_cadenaConexion, npgsql => npgsql.MigrationsAssembly("CaeManager.Migrations.PostgreSQL"))
                .AddInterceptors(new TenantSelladoInterceptor(tenantPorAmbito))
                .Options,
            new EphemeralDataProtectionProvider(), tenantPorAmbito);
        await _propietario.Database.MigrateAsync();

        Tenant tenant = new("Tenant beneficiario medido"), otro = new("Otro Tenant beneficiario");
        _propietario.Tenants.AddRange(tenant, otro);
        await _propietario.SaveChangesAsync();
        _tenant = tenant.Id;
        await SembrarTenantMedidoAsync(tenant.Id);
        await SembrarOtroTenantAsync(otro.Id);

        var tenantDeLaPeticion = new TenantActualDeLaPeticion(tenant.Id);
        _runtime = new CaeManagerDbContext(
            new DbContextOptionsBuilder<CaeManagerDbContext>()
                .UseNpgsql(BaseDatosPostgresDePruebas.CadenaComoRuntime(_cadenaConexion))
                .AddInterceptors(
                    new TenantSelladoInterceptor(tenantDeLaPeticion),
                    new TenantRlsConnectionInterceptor(tenantDeLaPeticion, new SinClienteActivo(),
                        new CurrentUserServiceFalso(Guid.NewGuid(), tenantOrigenId: tenant.Id), BaseDatosPostgresDePruebas.FirmanteContextoRls))
                .Options,
            new EphemeralDataProtectionProvider(), tenantDeLaPeticion);
    }

    public async Task DisposeAsync()
    {
        await _runtime.DisposeAsync();
        await _propietario.DisposeAsync();
        await BaseDatosPostgresDePruebas.EliminarAsync(_cadenaConexion);
    }

    [Fact]
    public async Task PostgreSQL_agrupa_por_el_mismo_dia_de_negocio_que_la_regla_en_CSharp()
    {
        var porDia = await ObtenerPulsoEquipoQueryHandler
            .ContarPorDia(_runtime.AprobacionesDocumento, _runtime.Documentos, [_zoe]).ToListAsync();

        porDia.ToDictionary(d => DateOnly.FromDateTime(d.Dia), d => d.Total)
            .Should().Equal(InstantesDeDentro.GroupBy(i => DiaDeNegocio.De(i)).ToDictionary(g => g.Key, g => g.Count()));
    }

    [Fact]
    public async Task El_pulso_respeta_la_cartera_y_el_Tenant()
    {
        using var _ = RelojDePrueba.FijarEn(Ahora);

        // Dentro empatan a dos la semana del 23 de marzo y la del 20 de octubre: gana la más reciente.
        (await PulsoAsync(CarteraConIdsDelOtroTenant())).Should().Be(new PulsoEquipoDto(1, 2, 2, new DateOnly(2026, 3, 23), false));
        (await PulsoAsync(new AlcanceDatosServiceFalso())).Should().Be(new PulsoEquipoDto(1, 2, 4, new DateOnly(2026, 3, 16), false),
            "sin restricción se suman las tres de fuera de la cartera; las del otro Tenant, nunca");
        (await PulsoAsync(new AlcanceDatosServiceFalso(trabajadorIds: []))).Should().Be(new PulsoEquipoDto(0, 0, 0, null, false));
    }

    [Fact]
    public async Task El_proximo_vencimiento_respeta_la_cartera_y_el_Tenant_y_desempata_por_nombre_ordinal()
    {
        using var _ = RelojDePrueba.FijarEn(Ahora);

        (await ProximoAsync(CarteraConIdsDelOtroTenant())).Should().Be(
            new ProximoVencimientoDto("Zoe Pérez", "Formación de prueba", new DateOnly(2026, 4, 20), 20),
            "empata con Álvaro el mismo día y en orden ordinal la «Z» va antes que la «Á»; ni lo vencido ni lo sustituido cuentan");
        (await ProximoAsync(new AlcanceDatosServiceFalso())).Should().Be(
            new ProximoVencimientoDto("Berta Pérez", "Formación de prueba", new DateOnly(2026, 4, 5), 5),
            "sin restricción se ve lo de fuera de la cartera; lo del otro Tenant vence antes y no aparece");
        (await ProximoAsync(new AlcanceDatosServiceFalso(trabajadorIds: []))).Should().BeNull();
    }

    [Fact]
    public async Task El_proximo_vencimiento_usa_la_fecha_de_un_Centro_visible_que_lo_adelanta()
    {
        using var _ = RelojDePrueba.FijarEn(Ahora);
        await SembrarCentroQuePideRenovarAZoeCadaTresMesesAsync();

        var proximo = await ProximoAsync(CarteraConIdsDelOtroTenant());

        proximo!.FechaVencimiento.Should().Be(new DateOnly(2026, 4, 10), "la emisión más tres meses llega antes que el 20 de abril");
        proximo.TrabajadorNombre.Should().Be("Zoe Pérez");
        proximo.Adelanto!.Centros.Should().ContainSingle().Which.CentroNombre.Should().Be("Planta Norte");
        (await ProximoAsync(new AlcanceDatosServiceFalso(trabajadorIds: [_zoe, _alvaro], centroIds: []))).Should().Be(
            new ProximoVencimientoDto("Zoe Pérez", "Formación de prueba", new DateOnly(2026, 4, 20), 20),
            "una lista de Centros vacía es ninguno: vuelve la fecha propia");
    }

    private AlcanceDatosServiceFalso CarteraConIdsDelOtroTenant() => new(trabajadorIds: [_zoe, _alvaro, _trabajadorB]);

    private Task<PulsoEquipoDto> PulsoAsync(IAlcanceDatosService alcance) =>
        new ObtenerPulsoEquipoQueryHandler(_runtime, alcance).Handle(new ObtenerPulsoEquipoQuery(), CancellationToken.None);

    private Task<ProximoVencimientoDto?> ProximoAsync(IAlcanceDatosService alcance) =>
        new ObtenerProximoVencimientoQueryHandler(_runtime, _runtime, _runtime, _runtime, _runtime, alcance)
            .Handle(new ObtenerProximoVencimientoQuery(), CancellationToken.None);

    private async Task SembrarTenantMedidoAsync(Guid tenant)
    {
        using var ambito = AmbitoTenantExplicito.Establecer(tenant);
        var (empresa, tipo) = await SembrarEmpresaYTipoAsync("Montajes Springfield S.L.");
        var zoe = Trabajador.DeEmpresa(empresa, "Zoe", "Pérez", DniValido(10000001));
        var alvaro = Trabajador.DeEmpresa(empresa, "Álvaro", "Pérez", DniValido(10000002));
        var fuera = Trabajador.DeEmpresa(empresa, "Berta", "Pérez", DniValido(10000003));
        _propietario.Trabajadores.AddRange(zoe, alvaro, fuera);

        var deZoe = VenceEl(zoe, tipo, new DateOnly(2026, 4, 20));
        var sustituido = VenceEl(zoe, tipo, new DateOnly(2026, 4, 2));
        var deFuera = VenceEl(fuera, tipo, new DateOnly(2026, 4, 5));
        _propietario.Documentos.AddRange(deZoe, sustituido, deFuera,
            VenceEl(zoe, tipo, new DateOnly(2026, 3, 20)), VenceEl(alvaro, tipo, new DateOnly(2026, 4, 20)));
        await _propietario.SaveChangesAsync();
        sustituido.SustituirPor(deZoe, MotivoSustitucionDocumento.Renovacion, DateTime.UtcNow);

        Aprobar(deZoe, InstantesDeDentro);
        Aprobar(deFuera, Utc(2026, 3, 17, 10, 0, 0), Utc(2026, 3, 17, 11, 0, 0), Utc(2026, 3, 17, 12, 0, 0));
        await _propietario.SaveChangesAsync();
        (_zoe, _alvaro) = (zoe.Id, alvaro.Id);
    }

    private async Task SembrarCentroQuePideRenovarAZoeCadaTresMesesAsync()
    {
        using var ambito = AmbitoTenantExplicito.Establecer(_tenant);
        var contratista = await _propietario.Empresas.Select(e => e.Id).SingleAsync();
        var tipo = await _propietario.TiposDocumento.Select(t => t.Id).SingleAsync();
        var clienteEmpresarial = new Empresa("Refrielectric S.A.", "A82009812");
        _propietario.Empresas.Add(clienteEmpresarial);
        await _propietario.SaveChangesAsync();
        var centro = new Centro(clienteEmpresarial.Id, contratista, "Planta Norte");
        _propietario.Centros.Add(centro);
        await _propietario.SaveChangesAsync();
        _propietario.Asignaciones.Add(new Asignacion(_zoe, centro.Id, new DateOnly(2026, 1, 10)));
        _propietario.TiposDocumentoCentros.Add(new TipoDocumentoCentro(tipo, centro.Id, periodicidadEspecialMeses: 3));
        await _propietario.SaveChangesAsync();
    }

    private async Task SembrarOtroTenantAsync(Guid otroTenant)
    {
        using var ambito = AmbitoTenantExplicito.Establecer(otroTenant);
        var (empresa, tipo) = await SembrarEmpresaYTipoAsync("Empresa del otro Tenant");
        var trabajador = Trabajador.DeEmpresa(empresa, "Ana", "Del otro Tenant", DniValido(20000001));
        _propietario.Trabajadores.Add(trabajador);
        var documento = VenceEl(trabajador, tipo, new DateOnly(2026, 4, 1));
        _propietario.Documentos.Add(documento);
        await _propietario.SaveChangesAsync();

        Aprobar(documento, Enumerable.Range(0, 5).Select(i => Utc(2026, 3, 30, 10, i, 0)).ToArray());
        await _propietario.SaveChangesAsync();
        _trabajadorB = trabajador.Id;
    }

    private async Task<(Guid Empresa, Guid Tipo)> SembrarEmpresaYTipoAsync(string razonSocial)
    {
        var empresa = new Empresa(razonSocial, "B87654323");
        var tipo = new TipoDocumento("Formación de prueba", 12, aplicaVencimientoAutomatico: true, orden: 1, AmbitoAplicacion.Trabajador);
        _propietario.Empresas.Add(empresa);
        _propietario.TiposDocumento.Add(tipo);
        await _propietario.SaveChangesAsync();
        return (empresa.Id, tipo.Id);
    }

    private static Documento VenceEl(Trabajador trabajador, Guid tipo, DateOnly fecha) =>
        Documento.DeTrabajador(trabajador.Id, tipo, new DateOnly(2026, 1, 10), VigenciaDocumento.VenceEl(fecha));

    private void Aprobar(Documento documento, params DateTime[] instantes)
    {
        foreach (var instante in instantes)
        {
            var aprobacion = AprobacionDocumento.CrearAutomatica(documento.Id, 95);
            _propietario.AprobacionesDocumento.Add(aprobacion);
            _propietario.Entry(aprobacion).Property(a => a.CreadaEnUtc).CurrentValue = instante;
        }
    }

    private static DateTime Utc(int anyo, int mes, int dia, int hora, int minuto, int segundo) =>
        new(anyo, mes, dia, hora, minuto, segundo, DateTimeKind.Utc);

    private static string DniValido(int numero) => $"{numero:D8}{"TRWAGMYFPDXBNJZSQVHLCKE"[numero % 23]}";

    private sealed class TenantActualPorAmbito : ITenantActual
    {
        public Guid? TenantId => AmbitoTenantExplicito.TenantIdActual;
    }

    /// <summary>Como el <c>TenantActual</c> real: primero el ámbito explícito, luego el Tenant de la sesión.</summary>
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
}
