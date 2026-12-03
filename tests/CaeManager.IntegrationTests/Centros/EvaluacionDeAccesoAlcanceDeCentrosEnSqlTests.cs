using System.Data.Common;
using CaeManager.Application.Centros;
using CaeManager.Application.Common;
using CaeManager.Domain.Asignaciones;
using CaeManager.Domain.Centros;
using CaeManager.Domain.Common;
using CaeManager.Domain.Configuracion;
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
using Microsoft.EntityFrameworkCore.Diagnostics;
using Npgsql;
using Xunit;

namespace CaeManager.IntegrationTests.Centros;

/// <summary>
/// R-03: <see cref="EvaluacionDeAccesoPorCentroService"/> filtra los requisitos bloqueantes por los Centros pedidos en la
/// consulta SQL, no después de traer todos los del Tenant. Bajo RLS real (<c>cae_app_runtime</c> con los interceptores de
/// sellado y de sesión RLS de producción, mismo arnés que <c>PendienteEnPlataformaBajoRlsTests</c>), con dos Tenants
/// propietarios sembrados igual:
/// <list type="bullet">
/// <item>el resultado de pedir un Centro es exactamente el de la evaluación completa en ese Centro, y nada del otro Tenant
/// aparece nunca;</item>
/// <item>la consulta etiquetada con <see cref="EvaluacionDeAccesoPorCentroService.EtiquetaRequisitosBloqueantes"/> trae solo
/// las filas del Centro pedido. Se mide reejecutando su SQL, con sus parámetros y en la misma conexión bajo RLS, envuelta en
/// un <c>count(*)</c>. La llamada sin Centros pedidos emite la misma consulta que había antes de R-03 para cualquier
/// llamada, así que su recuento es la medida «antes».</item>
/// </list>
/// La siembra va como propietario de la base, porque no es lo que se mide.
/// </summary>
public class EvaluacionDeAccesoAlcanceDeCentrosEnSqlTests : IAsyncLifetime
{
    /// <summary>Requisitos bloqueantes de un Centro de relleno: lo que antes se traía de más al pedir otro Centro.</summary>
    private const int RequisitosDeRelleno = 12;

    private readonly string _cadenaConexion = BaseDatosPostgresDePruebas.CadenaConexionUnica();
    private readonly CapturaDeLaCargaDeRequisitos _captura = new();
    private CaeManagerDbContext _propietario = null!;
    private CaeManagerDbContext _runtime = null!;
    private Escenario _sesion = null!;
    private Escenario _ajeno = null!;

    private sealed record Escenario(Guid Norte, Guid Sur, Guid Relleno, Guid Ana, Guid Beto);

    public async Task InitializeAsync()
    {
        var tenantPorAmbito = new TenantActualPorAmbito();
        var opcionesPropietario = new DbContextOptionsBuilder<CaeManagerDbContext>()
            .UseNpgsql(_cadenaConexion, npgsql => npgsql.MigrationsAssembly("CaeManager.Migrations.PostgreSQL"))
            .AddInterceptors(new TenantSelladoInterceptor(tenantPorAmbito))
            .Options;
        _propietario = new CaeManagerDbContext(opcionesPropietario, new EphemeralDataProtectionProvider(), tenantPorAmbito);
        await _propietario.Database.MigrateAsync();

        var tenantSesion = new Tenant("Tenant propietario de la sesión");
        var tenantAjeno = new Tenant("Tenant propietario ajeno");
        _propietario.Tenants.AddRange(tenantSesion, tenantAjeno);
        await _propietario.SaveChangesAsync();

        _sesion = await SembrarAsync(tenantSesion.Id);
        _ajeno = await SembrarAsync(tenantAjeno.Id);

        var tenantDeLaPeticion = new TenantActualDeLaPeticion(tenantSesion.Id);
        var usuario = new CurrentUserServiceFalso(Guid.NewGuid(), tenantOrigenId: tenantSesion.Id);
        var opcionesRuntime = new DbContextOptionsBuilder<CaeManagerDbContext>()
            .UseNpgsql(BaseDatosPostgresDePruebas.CadenaComoRuntime(_cadenaConexion))
            .AddInterceptors(
                new TenantSelladoInterceptor(tenantDeLaPeticion),
                new TenantRlsConnectionInterceptor(tenantDeLaPeticion, new SinClienteActivo(), usuario, BaseDatosPostgresDePruebas.FirmanteContextoRls),
                _captura)
            .Options;
        _runtime = new CaeManagerDbContext(opcionesRuntime, new EphemeralDataProtectionProvider(), tenantDeLaPeticion);
    }

    public async Task DisposeAsync()
    {
        await _runtime.DisposeAsync();
        await _propietario.DisposeAsync();
        await BaseDatosPostgresDePruebas.EliminarAsync(_cadenaConexion);
    }

    private EvaluacionDeAccesoPorCentroService Evaluacion() =>
        new(_runtime, _runtime, _runtime, _runtime, _runtime, new AlcanceDatosServiceFalso());

    /// <summary>Control del instrumento: la conexión de lectura está de verdad bajo RLS.</summary>
    [Fact]
    public async Task La_lectura_va_bajo_RLS_efectiva()
    {
        (await _runtime.TiposDocumentoCentros.IgnoreQueryFilters().CountAsync(tc => tc.CentroId == _ajeno.Norte)).Should().Be(0,
            "sin filtro global de EF, solo RLS puede ocultar los requisitos del Centro del Tenant ajeno");
        (await _runtime.TiposDocumentoCentros.IgnoreQueryFilters().CountAsync(tc => tc.CentroId == _sesion.Norte)).Should().Be(3,
            "control positivo: los del Tenant de la sesión sí se ven");
    }

    [Fact]
    public async Task Pedir_un_Centro_da_lo_mismo_que_la_evaluacion_completa_en_ese_Centro_y_nada_del_otro_Tenant()
    {
        var completa = await Evaluacion().EvaluarAsync(null, CancellationToken.None);

        completa.Requisitos.Select(r => r.CentroId).Distinct().Should().BeEquivalentTo([_sesion.Norte, _sesion.Sur, _sesion.Relleno],
            "control: los tres Centros del Tenant de la sesión tienen requisitos evaluados");
        completa.Requisitos.Should().Contain(r => ReglaBloqueoDeAcceso.Bloquea(r.Resultado.Situacion), "control: la Formación vencida de Beto bloquea");
        completa.Requisitos.Should().Contain(r => r.Resultado.Situacion == SituacionDeRequisitoBloqueante.Cumplido, "control: la de Ana cumple");
        completa.Requisitos.Should().NotContain(r => r.Ambito == AmbitoAplicacion.Vehiculo, "un tipo de Vehículo no tiene sujeto y no bloquea");

        foreach (var centro in new[] { _sesion.Norte, _sesion.Sur, _sesion.Relleno })
        {
            var deUno = await Evaluacion().EvaluarAsync([centro], CancellationToken.None);
            deUno.Requisitos.Should().BeEquivalentTo(completa.Requisitos.Where(r => r.CentroId == centro));
            deUno.Asignaciones.Should().BeEquivalentTo(completa.Asignaciones.Where(a => a.CentroId == centro));
        }

        var delAjeno = new[] { _ajeno.Norte, _ajeno.Sur, _ajeno.Relleno };
        completa.Requisitos.Should().NotContain(r => delAjeno.Contains(r.CentroId), "RLS: nada del otro Tenant");
        (await Evaluacion().EvaluarAsync(delAjeno, CancellationToken.None)).Should().BeSameAs(EvaluacionDeAccesoPorCentro.Vacia,
            "pedir los Centros del otro Tenant por su identificador no da nada");
        (await Evaluacion().EvaluarCentrosAsync([_ajeno.Norte], CancellationToken.None)).Should().BeSameAs(EvaluacionDeAccesoPorCentro.Vacia,
            "tampoco la evaluación del Tenant, que no aplica el alcance del usuario");
    }

    [Fact]
    public async Task La_carga_de_requisitos_trae_solo_las_filas_de_los_Centros_pedidos()
    {
        _captura.Reiniciar();
        await Evaluacion().EvaluarAsync(null, CancellationToken.None);
        var sinCentros = _captura.Consultas.Should().ContainSingle("la carga de requisitos va etiquetada y se emite una vez").Subject;
        var filasSinCentros = await FilasQueTraeAsync(sinCentros);

        _captura.Reiniciar();
        await Evaluacion().EvaluarAsync([_sesion.Norte], CancellationToken.None);
        var conNorte = _captura.Consultas.Should().ContainSingle().Subject;
        var filasConNorte = await FilasQueTraeAsync(conNorte);

        filasSinCentros.Should().Be(5 + RequisitosDeRelleno,
            "medida «antes» (la consulta de antes de R-03, para cualquier llamada): todos los requisitos bloqueantes del Tenant " +
            "de la sesión, Norte (3), Sur (2) y relleno; ninguno del Tenant ajeno, por RLS");
        filasConNorte.Should().Be(3,
            "medida «después»: solo los de Norte (Formación, Seguro e ITV; la ITV se descarta después por su ámbito)");
        conNorte.Parametros.Should().Contain(p => LlevaElCentro(p, _sesion.Norte), "el Centro pedido viaja como parámetro de la consulta");
        sinCentros.Parametros.Should().NotContain(p => LlevaElCentro(p, _sesion.Norte), "control: sin Centros pedidos no hay parámetro de Centro");
    }

    [Fact]
    public async Task Con_el_alcance_de_una_cartera_la_carga_trae_solo_las_filas_de_sus_Centros_visibles()
    {
        _captura.Reiniciar();
        var evaluacion = await new EvaluacionDeAccesoPorCentroService(
                _runtime, _runtime, _runtime, _runtime, _runtime, new AlcanceDatosServiceFalso(centroIds: [_sesion.Norte]))
            .EvaluarAsync(null, CancellationToken.None);

        evaluacion.Requisitos.Should().NotBeEmpty().And.OnlyContain(r => r.CentroId == _sesion.Norte);
        (await FilasQueTraeAsync(_captura.Consultas.Should().ContainSingle().Subject)).Should().Be(3,
            "Mi trabajo, la Bandeja y los KPIs piden todos los Centros visibles: con una cartera de un Centro, solo sus filas");
    }

    [Fact]
    public async Task El_sello_de_la_Visita_trae_solo_las_filas_del_Centro_de_la_Visita()
    {
        _captura.Reiniciar();
        var requisitos = await Evaluacion().EvaluarTrabajadoresEnCentroAsync(
            _sesion.Norte, [_sesion.Ana, _sesion.Beto], CancellationToken.None);

        requisitos.Should().NotBeEmpty().And.OnlyContain(r => r.CentroId == _sesion.Norte);
        (await FilasQueTraeAsync(_captura.Consultas.Should().ContainSingle().Subject)).Should().Be(3,
            "los requisitos de Norte, no los de Sur ni los del relleno, aunque Beto esté asignado a Sur");
    }

    /// <summary>Un parámetro de colección (<c>= ANY</c>) o escalar (<c>IN (@p1, …)</c>): según la traducción del proveedor.</summary>
    private static bool LlevaElCentro(NpgsqlParameter parametro, Guid centroId) =>
        parametro.Value is Guid id ? id == centroId : parametro.Value is IEnumerable<Guid> ids && ids.Contains(centroId);

    private async Task<int> FilasQueTraeAsync(ConsultaCapturada consulta)
    {
        await _runtime.Database.OpenConnectionAsync();
        try
        {
            await using var comando = _runtime.Database.GetDbConnection().CreateCommand();
            comando.CommandText = $"SELECT count(*) FROM ({consulta.Sql}\n) AS filas";
            foreach (var parametro in consulta.Parametros)
                comando.Parameters.Add(parametro.Clone());
            return Convert.ToInt32(await comando.ExecuteScalarAsync());
        }
        finally
        {
            await _runtime.Database.CloseConnectionAsync();
        }
    }

    /// <summary>
    /// En un Tenant: Norte exige con bloqueo una Formación (Trabajador), un Seguro (Empresa) y una ITV (Vehículo, sin
    /// sujeto); Sur, la Formación y el Seguro; el Centro de relleno, <see cref="RequisitosDeRelleno"/> tipos de Trabajador.
    /// Ana está en Norte y Sur con la Formación vigente; Beto, en Sur con la Formación vencida; Carla, en el relleno. La
    /// Empresa tiene el Seguro vigente.
    /// </summary>
    private async Task<Escenario> SembrarAsync(Guid tenantId)
    {
        using var ambito = AmbitoTenantExplicito.Establecer(tenantId);
        var hoy = DiaDeNegocio.Hoy();

        var cliente = Empresa.CrearComoCliente("Cervezas Duff Ibérica", "B12345674", false, null, null);
        var empresa = new Empresa("Montajes Springfield S.L.", "B87654323");
        _propietario.Empresas.AddRange(cliente, empresa);
        _propietario.ParametrosSistema.Add(new ParametroSistema(umbralAmbarDias: 30, umbralRojoDias: 15));
        var formacion = Tipo("Formación 60h", AmbitoAplicacion.Trabajador);
        var seguro = Tipo("Seguro RC", AmbitoAplicacion.Empresa);
        var itv = Tipo("ITV", AmbitoAplicacion.Vehiculo);
        var deRelleno = Enumerable.Range(1, RequisitosDeRelleno).Select(i => Tipo($"Curso {i}", AmbitoAplicacion.Trabajador)).ToList();
        _propietario.TiposDocumento.AddRange(new[] { formacion, seguro, itv }.Concat(deRelleno));
        await _propietario.SaveChangesAsync();

        var norte = new Centro(cliente.Id, empresa.Id, "Planta Norte");
        var sur = new Centro(cliente.Id, empresa.Id, "Planta Sur");
        var relleno = new Centro(cliente.Id, empresa.Id, "Almacén");
        var ana = Trabajador.DeEmpresa(empresa.Id, "Ana", "Simpson", "77189989B");
        var beto = Trabajador.DeEmpresa(empresa.Id, "Beto", "Flanders", "12345678Z");
        var carla = Trabajador.DeEmpresa(empresa.Id, "Carla", "Krabappel", "33333333P");
        _propietario.Centros.AddRange(norte, sur, relleno);
        _propietario.Trabajadores.AddRange(ana, beto, carla);
        await _propietario.SaveChangesAsync();

        _propietario.Asignaciones.AddRange(
            new Asignacion(ana.Id, norte.Id, hoy),
            new Asignacion(ana.Id, sur.Id, hoy),
            new Asignacion(beto.Id, sur.Id, hoy),
            new Asignacion(carla.Id, relleno.Id, hoy));
        _propietario.Documentos.AddRange(
            Documento.DeTrabajador(ana.Id, formacion.Id, hoy.AddDays(-5), VigenciaDocumento.VenceEl(hoy.AddYears(1))),
            Documento.DeTrabajador(beto.Id, formacion.Id, hoy.AddYears(-2), VigenciaDocumento.VenceEl(hoy.AddDays(-30))),
            Documento.DeEmpresa(empresa.Id, seguro.Id, hoy.AddDays(-5), VigenciaDocumento.VenceEl(hoy.AddYears(1))));

        _propietario.TiposDocumentoCentros.AddRange(
            new TipoDocumentoCentro(formacion.Id, norte.Id, bloqueaAcceso: true),
            new TipoDocumentoCentro(seguro.Id, norte.Id, bloqueaAcceso: true),
            new TipoDocumentoCentro(itv.Id, norte.Id, bloqueaAcceso: true),
            new TipoDocumentoCentro(formacion.Id, sur.Id, bloqueaAcceso: true),
            new TipoDocumentoCentro(seguro.Id, sur.Id, bloqueaAcceso: true));
        _propietario.TiposDocumentoCentros.AddRange(deRelleno.Select(t => new TipoDocumentoCentro(t.Id, relleno.Id, bloqueaAcceso: true)));
        await _propietario.SaveChangesAsync();

        return new Escenario(norte.Id, sur.Id, relleno.Id, ana.Id, beto.Id);
    }

    private static TipoDocumento Tipo(string nombre, AmbitoAplicacion ambito) =>
        new(nombre, null, aplicaVencimientoAutomatico: false, 1, ambito, requerido: RequisitoDocumental.Si);

    private sealed record ConsultaCapturada(string Sql, IReadOnlyList<NpgsqlParameter> Parametros);

    /// <summary>
    /// Guarda el SQL y los parámetros de la carga de requisitos bloqueantes, que se reconoce por su etiqueta
    /// (<see cref="EvaluacionDeAccesoPorCentroService.EtiquetaRequisitosBloqueantes"/>): el Pendiente en la plataforma y la
    /// carga de condiciones también leen <c>TiposDocumentoCentros</c> y no son lo que se mide.
    /// </summary>
    private sealed class CapturaDeLaCargaDeRequisitos : DbCommandInterceptor
    {
        private readonly List<ConsultaCapturada> _consultas = [];

        public IReadOnlyList<ConsultaCapturada> Consultas
        {
            get { lock (_consultas) return [.. _consultas]; }
        }

        public void Reiniciar()
        {
            lock (_consultas) _consultas.Clear();
        }

        public override InterceptionResult<DbDataReader> ReaderExecuting(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result)
        {
            Capturar(command);
            return base.ReaderExecuting(command, eventData, result);
        }

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            Capturar(command);
            return base.ReaderExecutingAsync(command, eventData, result, cancellationToken);
        }

        private void Capturar(DbCommand command)
        {
            if (!command.CommandText.Contains("-- " + EvaluacionDeAccesoPorCentroService.EtiquetaRequisitosBloqueantes, StringComparison.Ordinal))
                return;
            var parametros = command.Parameters.Cast<NpgsqlParameter>().Select(p => p.Clone()).ToList();
            lock (_consultas) _consultas.Add(new ConsultaCapturada(command.CommandText, parametros));
        }
    }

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
