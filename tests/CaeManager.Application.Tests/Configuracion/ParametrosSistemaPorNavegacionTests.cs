using CaeManager.Application.Alertas;
using CaeManager.Application.Alertas.Queries.ObtenerAlertas;
using CaeManager.Application.Asignaciones;
using CaeManager.Application.Bandeja.Queries.ObtenerBandejaGestor;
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
/// activo dentro del mismo circuito), sobrevivir a un Command, memoizar sin usuario o dar al recálculo del estado
/// materializado una entrada anterior a sus cerrojos. El reintento transaccional lo fija
/// <c>TransaccionDeComandoReintentoAlcanceTests</c> (CaeManager.Web.Tests), con la envoltura real.
/// </summary>
public class ParametrosSistemaPorNavegacionTests
{
    [Fact]
    public async Task Las_Queries_de_Inicio_leen_ParametrosSistema_una_vez_por_ambito()
    {
        var visita = new VisitaAInicio();
        var sinMemo = await visita.RecorrerAsync(conMemo: false);
        var conMemo = await visita.RecorrerAsync(conMemo: true);

        sinMemo.Lecturas.Should().BeGreaterThan(1, "control del instrumento: sin memo cada Query y cada paso del cálculo leen");
        conMemo.Lecturas.Should().Be(1, $"con el memo del ámbito la fila se lee una sola vez (sin memo: {sinMemo.Lecturas})");
        conMemo.Resultados.Should().HaveSameCount(sinMemo.Resultados);
        for (var i = 0; i < sinMemo.Resultados.Count; i++)
            conMemo.Resultados[i].Should().BeEquivalentTo(sinMemo.Resultados[i], $"el paso {i} calcula lo mismo con el memo que sin él");
    }

    [Fact]
    public async Task Con_otros_umbrales_los_pasos_de_la_visita_cambian_de_resultado()
    {
        // Control del instrumento de equivalencia: los resultados que se comparan dependen de verdad de los umbrales, así que
        // un paso que con el memo leyera otra fila (o ninguna) no daría lo mismo.
        var visita = new VisitaAInicio();
        var antes = await visita.RecorrerAsync(conMemo: true);
        visita.CambiarUmbrales(ambar: 2, rojo: 1);
        var despues = await visita.RecorrerAsync(conMemo: true);

        Enumerable.Range(0, antes.Resultados.Count)
            .Count(i => !Equivalentes(antes.Resultados[i], despues.Resultados[i]))
            .Should().BeGreaterThan(0);
    }

    private static bool Equivalentes(object a, object b)
    {
        try
        {
            a.Should().BeEquivalentTo(b);
            return true;
        }
        catch (Xunit.Sdk.XunitException)
        {
            return false;
        }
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
        // El Tenant efectivo no cambia: lo único que distingue las dos entradas es el ámbito explícito de la clave.
        var e = new Escenario();
        await e.Leer();

        using (AmbitoTenantExplicito.Establecer(e.TenantA))
        {
            e.Tenant.TenantId.Should().Be(e.TenantA);
            (await e.Leer()).UmbralAmbarDias.Should().Be(30);
            await e.Leer();
        }

        e.Contexto.Lecturas.Should().Be(2, "una lectura sin ámbito explícito y otra con él, que se reutiliza dentro");
    }

    /// <summary>
    /// La selección cambia mientras se resuelve la clave: el Tenant que nombra la consulta (el de antes) no es el de la clave
    /// (el de ahora), y la consulta todavía corre en el de antes. Sin la comprobación de que coinciden, la fila del Tenant A
    /// quedaría guardada bajo la clave del Tenant B y se serviría a B.
    /// </summary>
    [Fact]
    public async Task Si_la_seleccion_cambia_mientras_se_resuelve_la_clave_no_memoiza_la_fila_de_un_Tenant_bajo_la_clave_de_otro()
    {
        var tenantA = Guid.NewGuid();
        var tenantB = Guid.NewGuid();
        var tenant = new TenantMutable(tenantA);
        var contexto = new ConfiguracionContadora(tenant);
        contexto.Agregar(tenantA, ambar: 30, rojo: 7);
        contexto.Agregar(tenantB, ambar: 60, rojo: 20);
        var usuario = new UsuarioQueCambiaLaSeleccion(Guid.NewGuid(), tenantA);
        var memo = new MemoParametrosSistema(usuario, tenant);

        usuario.AlResolver = () => tenant.TenantId = tenantB;
        contexto.TenantDeLaConsulta = () => tenantA;
        (await contexto.LeerParametrosSistemaAsync(memo, CancellationToken.None)).UmbralAmbarDias
            .Should().Be(30, "la consulta corrió en el Tenant A y devuelve su fila, sin guardarla");

        usuario.AlResolver = null;
        contexto.TenantDeLaConsulta = null;
        (await contexto.LeerParametrosSistemaAsync(memo, CancellationToken.None)).UmbralAmbarDias
            .Should().Be(60, "con el Tenant B activo se lee su fila, no la del A guardada bajo su clave");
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

    /// <summary>
    /// El cuerpo de un Command llenó el memo y después otro circuito confirmó umbrales nuevos (y un relleno del Tenant entero
    /// pudo recalcular con ellos). El recálculo del estado materializado de este Command, ya bajo sus cerrojos, no puede
    /// calcular con la entrada vieja: lee la fila de ahora, una sola vez, y de esa lectura salen la frontera y el estado.
    /// </summary>
    [Fact]
    public async Task El_recalculo_del_estado_materializado_lee_los_umbrales_de_ahora_una_sola_vez_por_conjunto()
    {
        var e = new Escenario();
        (await e.Leer()).UmbralAmbarDias.Should().Be(30);
        e.Contexto.Reemplazar(e.TenantA, ambar: 45, rojo: 10);
        var lecturasAntes = e.Contexto.Lecturas;
        var mundo = new MundoAcreditaciones();
        var centro = mundo.Centro();
        var estado = new EstadoQueLeeLosUmbrales(e.Contexto, e.Memo);
        // Solo lo que el cálculo toca hasta el estado de Centro, donde el doble corta.
        var recalculo = new CaeManager.Application.EstadoMaterializado.RecalculoEstadoMaterializadoService(
            estado, null!, null!, mundo.CentrosContexto, null!, null!, null!, null!, e.Contexto, null!, null!, null!, null!, e.Memo);

        await Assert.ThrowsAsync<FinDelPaso>(() => recalculo.RecalcularClausuraAsync(
            new CaeManager.Application.EstadoMaterializado.ClausuraDeRecalculo([centro.Id], [], [], [centro.Id]),
            CancellationToken.None));

        estado.UmbralAmbarVisto.Should().Be(45, "el estado de Centro del recálculo usa los umbrales confirmados, no los memoizados antes");
        (e.Contexto.Lecturas - lecturasAntes).Should().Be(1, "la frontera de los documentos y el estado salen de la misma lectura");
    }

    // ---- Medida: las Queries de una visita a Inicio, sobre la misma siembra y el mismo ámbito --------------------

    /// <summary>
    /// Una misma siembra recorrida con y sin memo. Ejercita 8 de los 10 sitios migrados: los KPI, las Visitas urgentes,
    /// las Alertas, la Bandeja del Gestor CAE (con el resto de su cola vacía) y los cuatro pasos de
    /// <see cref="CalculoEstadoCentroService"/> (estado, cumplimiento, pares de Trabajador y pares de Empresa). Quedan fuera
    /// <c>ObtenerDesgloseDashboardQuery</c>, cuya consulta no corre sobre estos dobles en memoria, y
    /// <c>ObtenerMiTrabajoAgregadoQuery</c>, que recorre los Tenants beneficiarios autorizados por MediatR.
    /// </summary>
    private sealed class VisitaAInicio
    {
        private readonly Guid _tenant = Guid.NewGuid();
        private readonly MundoAcreditaciones _mundo = new();
        private readonly EmpresasQueryContextFalso _empresas = new();
        private readonly TenantMutable _tenantActual;
        private readonly ConfiguracionContadora _configuracion;
        private readonly Guid _centroId;

        public VisitaAInicio()
        {
            var hoy = DiaDeNegocio.Hoy();
            var formacion = _mundo.Tipo(RequisitoDocumental.Si, nombre: "Formación PRL");
            var trabajador = _mundo.Trabajador();
            // Con un Centro en el alcance, los KPI calculan su estado (CalculoEstadoCentroService), que también lee la fila.
            var centro = _mundo.Centro();
            _centroId = centro.Id;
            // El par del Trabajador en el Centro: el cumplimiento y los pares dependen de los umbrales.
            _mundo.Requisito(formacion, centro, incluido: true);
            _mundo.Asignacion(trabajador, centro);
            _mundo.DocumentosContexto.ListaDocumentos.Add(
                Documento.DeTrabajador(trabajador.Id, formacion.Id, hoy.AddYears(-1), VigenciaDocumento.VenceEl(hoy.AddDays(3))));

            _tenantActual = new TenantMutable(_tenant);
            _configuracion = new ConfiguracionContadora(_tenantActual);
            _configuracion.Agregar(_tenant, ambar: 30, rojo: 7);
        }

        public void CambiarUmbrales(int ambar, int rojo) => _configuracion.Reemplazar(_tenant, ambar, rojo);

        public async Task<(int Lecturas, IReadOnlyList<object> Resultados)> RecorrerAsync(bool conMemo)
        {
            var lecturasAntes = _configuracion.Lecturas;
            var memo = conMemo
                ? new MemoParametrosSistema(new CurrentUserServiceFalso(Guid.NewGuid(), "GestorCae", _tenant), _tenantActual)
                : null;
            var proyectos = new ProyectosQueryContextFalso();
            var alcance = new AlcanceDatosServiceFalso();
            var visitas = new VisitasVacias();
            var mundo = _mundo;
            var empresas = _empresas;
            var configuracion = _configuracion;

            var calculo = new CalculoEstadoCentroService(mundo.CentrosContexto, mundo.DocumentosContexto,
                mundo.TiposDocumentoContexto, mundo.TrabajadoresContexto, mundo.AsignacionesContexto,
                configuracion, empresas, proyectos, proyectos, memo);
            var acceso = new EvaluacionDeAccesoPorCentroService(mundo.CentrosContexto, mundo.TiposDocumentoContexto,
                mundo.TrabajadoresContexto, mundo.AsignacionesContexto, mundo.DocumentosContexto, alcance);
            var resultados = new List<object>();

            resultados.Add(await new ObtenerKpisDashboardQueryHandler(mundo.CentrosContexto, configuracion, mundo.DocumentosContexto,
                    mundo.TrabajadoresContexto, visitas, alcance, calculo, acceso, empresas, mundo.TiposDocumentoContexto, proyectos,
                    mundo.AsignacionesContexto, memoParametros: memo)
                .Handle(new ObtenerKpisDashboardQuery(), CancellationToken.None));
            resultados.Add(await new ObtenerVisitasQueryHandler(mundo.CentrosContexto, configuracion, mundo.DocumentosContexto, empresas,
                    mundo.TiposDocumentoContexto, visitas, alcance, mundo.TrabajadoresContexto, memo)
                .Handle(new ObtenerVisitasUrgentesQuery(), CancellationToken.None));
            resultados.Add(await new ObtenerAlertasQueryHandler(configuracion, mundo.DocumentosContexto, mundo.TiposDocumentoContexto,
                    mundo.TrabajadoresContexto, mundo.AsignacionesContexto, mundo.CentrosContexto, empresas,
                    new ResolverClientePrincipalService(mundo.AsignacionesContexto, mundo.CentrosContexto, empresas), alcance,
                    new DocumentosFaltantesService(mundo.TiposDocumentoContexto, mundo.DocumentosContexto, mundo.CentrosContexto),
                    proyectos, proyectos, memoParametros: memo)
                .Handle(new ObtenerAlertasQuery(), CancellationToken.None));
            resultados.Add(await new ObtenerBandejaGestorQueryHandler(new ColaVacia(), configuracion, memo)
                .Handle(new ObtenerBandejaGestorQuery(), CancellationToken.None));

            IReadOnlyList<Guid> centros = [_centroId];
            resultados.Add(await calculo.CalcularAsync(centros, CancellationToken.None));
            resultados.Add(await calculo.CalcularCumplimientoAsync(centros, CancellationToken.None));
            resultados.Add(await calculo.ObtenerParesExigidosAsync(centros, CancellationToken.None));
            resultados.Add(await calculo.ObtenerParesDeEmpresaExigidosAsync(centros, CancellationToken.None));

            return (_configuracion.Lecturas - lecturasAntes, resultados);
        }
    }

    /// <summary>El resto de la cola de la Bandeja, vacío: cada consulta que envía devuelve una lista sin elementos.</summary>
    private sealed class ColaVacia : IMediator
    {
        public Task<TResponse> Send<TResponse>(IRequest<TResponse> request, CancellationToken cancellationToken = default)
        {
            var tipo = typeof(TResponse);
            if (tipo.IsGenericType && tipo.GetGenericArguments() is [var elemento]
                && tipo.IsAssignableFrom(elemento.MakeArrayType()))
                return Task.FromResult((TResponse)(object)Array.CreateInstance(elemento, 0));
            throw new NotSupportedException($"{request.GetType().Name} devuelve {tipo.Name}");
        }

        public Task Send<TRequest>(TRequest request, CancellationToken cancellationToken = default) where TRequest : IRequest =>
            throw new NotSupportedException();
        public Task<object?> Send(object request, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public IAsyncEnumerable<TResponse> CreateStream<TResponse>(IStreamRequest<TResponse> request, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
        public IAsyncEnumerable<object?> CreateStream(object request, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
        public Task Publish(object notification, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task Publish<TNotification>(TNotification notification, CancellationToken cancellationToken = default)
            where TNotification : INotification => throw new NotSupportedException();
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

    private sealed class FinDelPaso : Exception;

    /// <summary>El estado de Centro del recálculo: lee los umbrales como el servicio real (por el memo) y corta ahí.</summary>
    private sealed class EstadoQueLeeLosUmbrales(IConfiguracionQueryContext contexto, MemoParametrosSistema memo) : ICalculoEstadoCentroService
    {
        public int? UmbralAmbarVisto { get; private set; }

        public async Task<IReadOnlyDictionary<Guid, ResultadoEstadoCentro>> CalcularAsync(
            IReadOnlyList<Guid> centroIds, CancellationToken cancellationToken)
        {
            UmbralAmbarVisto = (await contexto.LeerParametrosSistemaAsync(memo, cancellationToken)).UmbralAmbarDias;
            throw new FinDelPaso();
        }

        public Task<IReadOnlyDictionary<Guid, FraccionCumplimiento>> CalcularCumplimientoAsync(
            IReadOnlyList<Guid> centroIds, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<IReadOnlyList<ParDocumentalExigido>> ObtenerParesExigidosAsync(
            IReadOnlyList<Guid> centroIds, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<IReadOnlyList<ParDocumentalDeEmpresaExigido>> ObtenerParesDeEmpresaExigidosAsync(
            IReadOnlyList<Guid> centroIds, CancellationToken cancellationToken) => throw new NotSupportedException();
    }

    /// <summary>Usuario cuyo primer paso de la resolución de la clave ejecuta <see cref="AlResolver"/> (un cambio de selección).</summary>
    private sealed class UsuarioQueCambiaLaSeleccion(Guid usuarioId, Guid tenantOrigenId) : ICurrentUserService
    {
        public Action? AlResolver { get; set; }

        public Task<Guid?> ObtenerUsuarioActualIdAsync()
        {
            AlResolver?.Invoke();
            return Task.FromResult<Guid?>(usuarioId);
        }

        public Task<string?> ObtenerRolEfectivoAsync() => Task.FromResult<string?>("GestorCae");
        public Task<string?> ObtenerRolOrigenAsync() => ObtenerRolEfectivoAsync();
        public Task<Guid?> ObtenerTenantOrigenIdAsync() => Task.FromResult<Guid?>(tenantOrigenId);
        public Task<bool> TieneDobleFactorActivoAsync() => Task.FromResult(true);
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
