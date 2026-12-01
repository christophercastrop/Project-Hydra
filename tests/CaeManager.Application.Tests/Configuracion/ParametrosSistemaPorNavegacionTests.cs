using CaeManager.Application.Alertas;
using CaeManager.Application.Alertas.Queries.ObtenerAlertas;
using CaeManager.Application.Asignaciones;
using CaeManager.Application.Centros;
using CaeManager.Application.Clientes;
using CaeManager.Application.Common;
using CaeManager.Application.Configuracion;
using CaeManager.Application.Dashboard.Queries;
using CaeManager.Application.Documentos;
using CaeManager.Application.Tests.Clientes;
using CaeManager.Application.Tests.Documentos;
using CaeManager.Application.Tests.Integraciones;
using CaeManager.Application.Tests.Proyectos;
using CaeManager.Application.Tests.Reportes;
using CaeManager.Application.Visitas;
using CaeManager.Application.Visitas.Queries.ObtenerVisitas;
using CaeManager.Domain.Common;
using CaeManager.Domain.Configuracion;
using CaeManager.Domain.Documentos;
using CaeManager.Domain.Visitas;
using FluentAssertions;
using MediatR;

namespace CaeManager.Application.Tests.Configuracion;

/// <summary>
/// La fila de <see cref="ParametroSistema"/> del Tenant efectivo se lee una vez por ámbito (petición o circuito) en el
/// camino de Inicio, no una vez por Query y por paso del cálculo del estado de Centro (<see cref="MemoParametrosSistema"/>).
/// Fija también lo que el memo no puede hacer: servir la fila de un Tenant a otro (incluido el cambio de Tenant beneficiario
/// activo dentro del mismo circuito), sobrevivir a un Command o memoizar sin usuario.
/// </summary>
public class ParametrosSistemaPorNavegacionTests
{
    [Fact]
    public async Task Las_Queries_de_Inicio_leen_ParametrosSistema_una_vez_por_ambito()
    {
        var sinMemo = await LecturasDeUnaVisitaAInicio(conMemo: false);
        var conMemo = await LecturasDeUnaVisitaAInicio(conMemo: true);

        sinMemo.Should().BeGreaterThan(1, "control del instrumento: sin memo cada Query y cada paso del cálculo leen");
        conMemo.Should().Be(1, $"con el memo del ámbito la fila se lee una sola vez (sin memo: {sinMemo})");
    }

    [Fact]
    public async Task Otro_Tenant_beneficiario_activo_en_el_mismo_circuito_lee_su_propia_fila()
    {
        var e = new Escenario();
        var tenantB = Guid.NewGuid();
        e.Contexto.Agregar(tenantB, ambar: 60, rojo: 20);

        (await e.Leer()).UmbralAmbarDias.Should().Be(30);
        e.Tenant.TenantId = tenantB;
        (await e.Leer()).UmbralAmbarDias.Should().Be(60, "la entrada del Tenant anterior no se sirve al nuevo");
        e.Tenant.TenantId = e.TenantA;
        (await e.Leer()).UmbralAmbarDias.Should().Be(30);
        e.Tenant.TenantId = tenantB;
        (await e.Leer()).UmbralAmbarDias.Should().Be(60);

        e.Contexto.Lecturas.Should().Be(2, "una lectura por Tenant; volver a uno ya leído reutiliza su entrada");
    }

    [Fact]
    public async Task Con_ambito_de_Tenant_explicito_no_reutiliza_la_entrada_sin_el()
    {
        var e = new Escenario();
        var tenantB = Guid.NewGuid();
        e.Contexto.Agregar(tenantB, ambar: 60, rojo: 20);
        await e.Leer();

        using (AmbitoTenantExplicito.Establecer(tenantB))
        {
            e.Tenant.TenantId = tenantB;
            (await e.Leer()).UmbralAmbarDias.Should().Be(60);
        }

        e.Contexto.Lecturas.Should().Be(2);
    }

    [Fact]
    public async Task Si_la_seleccion_cambia_entre_la_clave_y_la_consulta_no_guarda_la_fila_de_otro_Tenant()
    {
        var e = new Escenario();
        var tenantB = Guid.NewGuid();
        e.Contexto.Agregar(tenantB, ambar: 60, rojo: 20);
        // La consulta corre ya con el Tenant B (filtro global), pero la clave se resolvió con el A.
        e.Contexto.TenantDeLaConsulta = () => tenantB;

        await Assert.ThrowsAsync<InvalidOperationException>(() => e.Leer());

        e.Contexto.TenantDeLaConsulta = null;
        (await e.Leer()).UmbralAmbarDias.Should().Be(30, "el fallo no se guardó bajo la clave del Tenant A");
    }

    [Fact]
    public async Task Un_Command_invalida_y_la_lectura_siguiente_ve_el_cambio()
    {
        var e = new Escenario();
        (await e.Leer()).UmbralAmbarDias.Should().Be(30);
        e.Contexto.Reemplazar(e.TenantA, ambar: 45, rojo: 10);
        (await e.Leer()).UmbralAmbarDias.Should().Be(30, "dentro de la caducidad y sin Command, el memo sirve la fila leída");

        await new InvalidacionAlcanceBehavior<ComandoFalso, Result>(new InvalidadorAlcanceInerte(), [e.Memo])
            .Handle(new ComandoFalso(), _ => Task.FromResult(Result.Exito()), CancellationToken.None);

        (await e.Leer()).UmbralAmbarDias.Should().Be(45);
        e.Contexto.Lecturas.Should().Be(2);
    }

    [Fact]
    public async Task Sin_usuario_no_memoiza()
    {
        var e = new Escenario(conUsuario: false);
        await e.Leer();
        await e.Leer();

        e.Contexto.Lecturas.Should().Be(2, "un trabajo en segundo plano lee en cada llamada, como antes");
    }

    // ---- Medida: las Queries de una visita a Inicio, sobre la misma siembra y el mismo ámbito --------------------

    private static async Task<int> LecturasDeUnaVisitaAInicio(bool conMemo)
    {
        var hoy = DiaDeNegocio.Hoy();
        var tenant = Guid.NewGuid();
        var mundo = new MundoAcreditaciones();
        var empresas = new EmpresasQueryContextFalso();
        var formacion = mundo.Tipo(RequisitoDocumental.Si, nombre: "Formación PRL");
        var trabajador = mundo.Trabajador();
        // Con un Centro en el alcance, los KPI calculan su estado (CalculoEstadoCentroService), que también lee la fila.
        mundo.Centro();
        mundo.DocumentosContexto.ListaDocumentos.Add(
            Documento.DeTrabajador(trabajador.Id, formacion.Id, hoy.AddYears(-1), VigenciaDocumento.VenceEl(hoy.AddDays(3))));

        var tenantActual = new TenantMutable(tenant);
        var configuracion = new ConfiguracionContadora(tenantActual);
        configuracion.Agregar(tenant, ambar: 30, rojo: 7);
        var memo = conMemo
            ? new MemoParametrosSistema(new CurrentUserServiceFalso(Guid.NewGuid(), "GestorCae", tenant), tenantActual)
            : null;
        var proyectos = new ProyectosQueryContextFalso();
        var alcance = new AlcanceDatosServiceFalso();
        var visitas = new VisitasVacias();

        var calculo = new CalculoEstadoCentroService(mundo.CentrosContexto, mundo.DocumentosContexto,
            mundo.TiposDocumentoContexto, mundo.TrabajadoresContexto, mundo.AsignacionesContexto,
            configuracion, empresas, proyectos, proyectos, memo);
        var acceso = new EvaluacionDeAccesoPorCentroService(mundo.CentrosContexto, mundo.TiposDocumentoContexto,
            mundo.TrabajadoresContexto, mundo.AsignacionesContexto, mundo.DocumentosContexto, alcance);

        await new ObtenerKpisDashboardQueryHandler(mundo.CentrosContexto, configuracion, mundo.DocumentosContexto,
                mundo.TrabajadoresContexto, visitas, alcance, calculo, acceso, empresas, mundo.TiposDocumentoContexto, proyectos,
                memoParametros: memo)
            .Handle(new ObtenerKpisDashboardQuery(), CancellationToken.None);
        await new ObtenerVisitasQueryHandler(mundo.CentrosContexto, configuracion, mundo.DocumentosContexto, empresas,
                mundo.TiposDocumentoContexto, visitas, alcance, mundo.TrabajadoresContexto, memo)
            .Handle(new ObtenerVisitasUrgentesQuery(), CancellationToken.None);
        // ObtenerDesgloseDashboardQuery también lee por el memo, pero su consulta no corre sobre estos dobles en memoria.
        await new ObtenerAlertasQueryHandler(configuracion, mundo.DocumentosContexto, mundo.TiposDocumentoContexto,
                mundo.TrabajadoresContexto, mundo.AsignacionesContexto, mundo.CentrosContexto, empresas,
                new ResolverClientePrincipalService(mundo.AsignacionesContexto, mundo.CentrosContexto, empresas), alcance,
                new DocumentosFaltantesService(mundo.TiposDocumentoContexto, mundo.DocumentosContexto, mundo.CentrosContexto),
                proyectos, proyectos, memoParametros: memo)
            .Handle(new ObtenerAlertasQuery(), CancellationToken.None);

        return configuracion.Lecturas;
    }

    // ---- Dobles --------------------------------------------------------------------------------------------------

    private sealed class Escenario
    {
        public Guid TenantA { get; } = Guid.NewGuid();
        public TenantMutable Tenant { get; }
        public ConfiguracionContadora Contexto { get; }
        public MemoParametrosSistema Memo { get; }

        public Escenario(bool conUsuario = true)
        {
            Tenant = new TenantMutable(TenantA);
            Contexto = new ConfiguracionContadora(Tenant);
            Contexto.Agregar(TenantA, ambar: 30, rojo: 7);
            Memo = new MemoParametrosSistema(
                new CurrentUserServiceFalso(conUsuario ? Guid.NewGuid() : null, "GestorCae", TenantA), Tenant);
        }

        public Task<ParametroSistema> Leer() => Contexto.LeerParametrosSistemaAsync(Memo, CancellationToken.None);
    }

    private sealed class TenantMutable(Guid? tenantId) : ITenantActual
    {
        public Guid? TenantId { get; set; } = tenantId;
    }

    /// <summary>
    /// Cuenta cada consulta sobre <see cref="IConfiguracionQueryContext.ParametrosSistema"/> y aplica, como el filtro global
    /// de EF, el Tenant efectivo (o el de <see cref="TenantDeLaConsulta"/>, para simular una selección que cambia a mitad).
    /// </summary>
    private sealed class ConfiguracionContadora(ITenantActual tenant) : IConfiguracionQueryContext
    {
        private readonly ConfiguracionQueryContextFalso _base = new();

        public int Lecturas { get; private set; }
        public Func<Guid?>? TenantDeLaConsulta { get; set; }

        public void Agregar(Guid tenantId, int ambar, int rojo)
        {
            var fila = new ParametroSistema(ambar, rojo);
            typeof(EntidadConTenant).GetProperty(nameof(EntidadConTenant.TenantId))!.SetValue(fila, tenantId);
            _base.ListaParametrosSistema.Add(fila);
        }

        /// <summary>Otra escritura confirmada: una consulta sin seguimiento devuelve después otra instancia.</summary>
        public void Reemplazar(Guid tenantId, int ambar, int rojo)
        {
            _base.ListaParametrosSistema.RemoveAll(p => p.TenantId == tenantId);
            Agregar(tenantId, ambar, rojo);
        }

        public IQueryable<ParametroSistema> ParametrosSistema
        {
            get
            {
                Lecturas++;
                var filtro = TenantDeLaConsulta?.Invoke() ?? tenant.TenantId;
                return new TestAsyncQueryable<ParametroSistema>(
                    _base.ListaParametrosSistema.Where(p => p.TenantId == filtro).ToList().AsQueryable());
            }
        }

        public IQueryable<PreferenciaDashboardUsuario> PreferenciasDashboardUsuario => _base.PreferenciasDashboardUsuario;
        public IQueryable<FiltroGuardado> FiltrosGuardados => _base.FiltrosGuardados;
        public IQueryable<OrdenCajasFicha> OrdenesCajasFicha => _base.OrdenesCajasFicha;
        public IQueryable<EstadoAutomatizacion> EstadosAutomatizacion => _base.EstadosAutomatizacion;
    }

    private sealed class VisitasVacias : IVisitasQueryContext
    {
        public IQueryable<Visita> Visitas => new TestAsyncQueryable<Visita>(Array.Empty<Visita>().AsQueryable());
        public IQueryable<VisitaTrabajador> VisitasTrabajadores =>
            new TestAsyncQueryable<VisitaTrabajador>(Array.Empty<VisitaTrabajador>().AsQueryable());
    }

    private sealed record ComandoFalso : ICommand;
}
