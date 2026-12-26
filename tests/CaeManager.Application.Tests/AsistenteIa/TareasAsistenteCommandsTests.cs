using CaeManager.Application.AsistenteIa.Tareas;
using CaeManager.Application.AsistenteIa.Tareas.Commands;
using CaeManager.Application.AsistenteIa.Tareas.Queries;
using CaeManager.Application.Common;
using CaeManager.Application.Tests.Integraciones;
using CaeManager.Domain.AsistenteIa;
using CaeManager.Domain.Common;
using FluentAssertions;
using Xunit;

namespace CaeManager.Application.Tests.AsistenteIa;

/// <summary>
/// Capa de aplicación de la tarea del asistente: quién es la persona, en qué
/// Tenant trabaja y por qué vía, y que un Command nunca toca la tarea de otra
/// persona. Las transiciones las prueba el dominio; aquí se prueba que sus
/// rechazos llegan como <see cref="Result"/> sin guardar nada.
/// </summary>
public class TareasAsistenteCommandsTests
{
    private readonly Guid _persona = Guid.NewGuid();
    private readonly Guid _tenantPropio = Guid.NewGuid();
    private readonly Guid _tenantBeneficiario = Guid.NewGuid();
    private readonly RepositorioEnMemoria _repositorio = new();
    private readonly UnidadDeTrabajoContada _unidad = new();

    // ── Resolución de la persona ──────────────────────────────────────────

    [Fact]
    public async Task Una_persona_en_su_propio_Tenant_abre_una_tarea_con_via_normal()
    {
        var resultado = await Crear(ActorAuditoria.Normal(_persona), _tenantPropio, _tenantPropio);

        resultado.EsExitoso.Should().BeTrue();
        var tarea = _repositorio.Tareas.Single();
        tarea.ActorRealUsuarioId.Should().Be(_persona);
        tarea.TenantOrigenId.Should().Be(_tenantPropio);
        tarea.ViaAcceso.Should().Be(Domain.Auditoria.TipoViaAccesoAuditoria.Normal);
        tarea.Turnos.Single().TextoOriginal.Should().Be("Alta del Centro Norte");
        _unidad.Guardados.Should().Be(1);
    }

    [Fact]
    public async Task Un_Gestor_CAE_de_un_Operador_CAE_externo_abre_la_tarea_por_su_Asignacion_de_Operacion()
    {
        var asignacion = Guid.NewGuid();
        var actor = new ActorAuditoria(_persona, null, TipoViaAcceso.OperacionDelegada, asignacion);

        var resultado = await Crear(actor, tenantOrigen: _tenantPropio, tenantObjetivo: _tenantBeneficiario);

        resultado.EsExitoso.Should().BeTrue();
        var tarea = _repositorio.Tareas.Single();
        tarea.TenantOrigenId.Should().Be(_tenantPropio);
        tarea.ViaAcceso.Should().Be(Domain.Auditoria.TipoViaAccesoAuditoria.OperacionDelegada);
        tarea.ViaAccesoId.Should().Be(asignacion);
    }

    [Fact]
    public async Task Otro_Tenant_con_via_normal_no_basta_una_coordenada_de_contexto_no_es_autoridad()
    {
        var resultado = await Crear(ActorAuditoria.Normal(_persona), tenantOrigen: _tenantPropio, tenantObjetivo: _tenantBeneficiario);

        resultado.Error.Codigo.Should().Be("TareaAsistente.TenantSinOperacion");
        _repositorio.Tareas.Should().BeEmpty();
        _unidad.Guardados.Should().Be(0);
    }

    [Fact]
    public async Task Una_Sesion_Privilegiada_no_usa_el_asistente()
    {
        var actor = new ActorAuditoria(Guid.NewGuid(), _persona, TipoViaAcceso.SesionPrivilegiada, Guid.NewGuid());
        var usuario = new CurrentUserServiceFalso(actor.ActorRealUsuarioId, tenantOrigenId: _tenantPropio);

        var resultado = await CrearCon(actor, usuario, _tenantPropio);

        resultado.Error.Codigo.Should().Be("TareaAsistente.SesionPrivilegiada");
        _repositorio.Tareas.Should().BeEmpty();
    }

    [Fact]
    public async Task Sin_persona_resuelta_o_con_una_sesion_que_no_coincide_no_se_abre_nada()
    {
        (await Crear(ActorAuditoria.SinResolver, _tenantPropio, _tenantPropio)).Error.Codigo.Should().Be("TareaAsistente.SinPersona");

        var otra = new CurrentUserServiceFalso(Guid.NewGuid(), tenantOrigenId: _tenantPropio);
        (await CrearCon(ActorAuditoria.Normal(_persona), otra, _tenantPropio)).Error.Codigo.Should().Be("TareaAsistente.IdentidadIncoherente");

        (await Crear(ActorAuditoria.Normal(_persona), _tenantPropio, tenantObjetivo: null)).Error.Codigo.Should().Be("TareaAsistente.SinTenant");

        var delegadaSinAsignacion = new ActorAuditoria(_persona, null, TipoViaAcceso.OperacionDelegada, null);
        (await Crear(delegadaSinAsignacion, _tenantPropio, _tenantBeneficiario)).Error.Codigo.Should().Be("TareaAsistente.ViaDesconocida");

        _repositorio.Tareas.Should().BeEmpty();
        _unidad.Guardados.Should().Be(0);
    }

    // ── Modificación: solo la tarea propia ─────────────────────────────────

    [Fact]
    public async Task La_tarea_de_otra_persona_del_mismo_Tenant_se_trata_como_inexistente()
    {
        var ajena = new TareaAsistente(Guid.NewGuid(), null, _tenantPropio, Domain.Auditoria.TipoViaAccesoAuditoria.Normal, null, DateTime.UtcNow);
        _repositorio.Tareas.Add(ajena);

        var resultado = await new DescartarTareaAsistenteCommandHandler(Modificacion(ActorAuditoria.Normal(_persona), _tenantPropio))
            .Handle(new DescartarTareaAsistenteCommand(ajena.Id), CancellationToken.None);

        resultado.Error.Codigo.Should().Be("TareaAsistente.NoEncontrada");
        ajena.Estado.Should().Be(EstadoTareaAsistente.Conversando);
        _unidad.Guardados.Should().Be(0);
    }

    [Fact]
    public async Task Descartar_tras_un_conflicto_relee_la_tarea_aunque_el_contexto_rastree_la_version_intermedia()
    {
        var intermedia = TareaPropiaConPlanListo();
        var handler = new DescartarTareaAsistenteCommandHandler(Modificacion(ActorAuditoria.Normal(_persona), _tenantPropio));
        var rechazo = await handler.Handle(new(intermedia.Id, VersionVista: Guid.NewGuid()), CancellationToken.None);
        rechazo.Error.Codigo.Should().Be(ConcurrenciaOptimista.CodigoConflicto);
        _unidad.Guardados.Should().Be(0);

        // Otra pestaña sustituye el plan. La lista lee la versión nueva, pero el contexto conserva la anterior.
        var actual = new TareaAsistente(_persona, null, _tenantPropio, Domain.Auditoria.TipoViaAccesoAuditoria.Normal, null, DateTime.UtcNow);
        typeof(TareaAsistente).GetProperty(nameof(TareaAsistente.Id))!.SetValue(actual, intermedia.Id);
        actual.GuardarPlan([new("alta_cliente_empresarial", "{}", null, [], [])], true, DateTime.UtcNow);
        _repositorio.Tareas[0] = actual;
        var lista = new ListarTareasAsistenteQueryHandler(_repositorio, new ActorFijo(ActorAuditoria.Normal(_persona)),
            new CurrentUserServiceFalso(_persona, tenantOrigenId: _tenantPropio), new TenantFijo(_tenantPropio));
        var vista = (await lista.Handle(new(), CancellationToken.None)).Valor.Single();
        vista.Version.Should().NotBe(intermedia.Version);
        (await _repositorio.ObtenerDePersonaAsync(vista.Id, _persona, CancellationToken.None)).Should().BeSameAs(intermedia);

        var descarte = await handler.Handle(new(vista.Id, VersionVista: vista.Version), CancellationToken.None);

        descarte.EsExitoso.Should().BeTrue();
        _unidad.Guardados.Should().Be(1);
        actual.Estado.Should().Be(EstadoTareaAsistente.Descartada);
        actual.Pasos.Single().Estado.Should().Be(EstadoPasoTareaAsistente.Descartado);
    }

    [Fact]
    public async Task Descartar_un_plan_parcial_exige_la_version_vista_tras_refrescar()
    {
        var tarea = TareaPropiaConPlanListo();
        var ahora = DateTime.UtcNow;
        tarea.GuardarPlan([
            new("alta_centro", "{}", null, [], []),
            new("alta_cliente_empresarial", "{}", null, [], []),
        ], true, ahora);
        var lista = new ListarTareasAsistenteQueryHandler(_repositorio, new ActorFijo(ActorAuditoria.Normal(_persona)),
            new CurrentUserServiceFalso(_persona, tenantOrigenId: _tenantPropio), new TenantFijo(_tenantPropio));
        var anterior = (await lista.Handle(new(), CancellationToken.None)).Valor.Single();
        anterior.Version.Should().Be(tarea.Version);

        tarea.ConfirmarPlan(_persona, null, ahora);
        tarea.RegistrarPasoEjecutado(tarea.Pasos[0].Id, Guid.NewGuid(), ahora);
        tarea.RegistrarPasoFallido(tarea.Pasos[1].Id, "Pendiente de reintento", ahora);
        // En memoria no interviene el interceptor que renueva la versión al guardar.
        typeof(TareaAsistente).GetProperty(nameof(TareaAsistente.Version))!.SetValue(tarea, Guid.NewGuid());
        var handler = new DescartarTareaAsistenteCommandHandler(Modificacion(ActorAuditoria.Normal(_persona), _tenantPropio));

        var obsoleto = await handler.Handle(new(anterior.Id, VersionVista: anterior.Version), CancellationToken.None);

        obsoleto.EsFallido.Should().BeTrue();
        obsoleto.Error.Codigo.Should().Be(ConcurrenciaOptimista.CodigoConflicto);
        _unidad.Guardados.Should().Be(0);
        tarea.Estado.Should().Be(EstadoTareaAsistente.Confirmada);
        tarea.Pasos.Select(p => p.Estado).Should().Equal(EstadoPasoTareaAsistente.Ejecutado, EstadoPasoTareaAsistente.Fallido);

        var actual = (await lista.Handle(new(), CancellationToken.None)).Valor.Single();
        actual.Version.Should().Be(tarea.Version);
        var vigente = await handler.Handle(new(actual.Id, VersionVista: actual.Version), CancellationToken.None);

        vigente.EsExitoso.Should().BeTrue();
        _unidad.Guardados.Should().Be(1);
        tarea.Estado.Should().Be(EstadoTareaAsistente.Descartada);
        tarea.Pasos[0].Estado.Should().Be(EstadoPasoTareaAsistente.Ejecutado);
    }

    [Fact]
    public async Task Confirmar_con_una_version_vista_antigua_no_confirma_un_plan_que_la_persona_no_vio()
    {
        var tarea = TareaPropiaConPlanListo();
        var modificacion = Modificacion(ActorAuditoria.Normal(_persona), _tenantPropio);

        var resultado = await new ConfirmarPlanTareaAsistenteCommandHandler(modificacion)
            .Handle(new ConfirmarPlanTareaAsistenteCommand(tarea.Id, Guid.NewGuid()), CancellationToken.None);

        resultado.EsFallido.Should().BeTrue();
        tarea.Estado.Should().Be(EstadoTareaAsistente.PlanListo);
        tarea.PlanConfirmadoEnUtc.Should().BeNull();
        _unidad.Guardados.Should().Be(0);
    }

    [Fact]
    public async Task Confirmar_con_la_version_vista_registra_al_Actor_real_y_al_Usuario_simulado_por_separado()
    {
        var tarea = TareaPropiaConPlanListo();
        var simulado = Guid.NewGuid();
        var actor = new ActorAuditoria(_persona, simulado, TipoViaAcceso.Normal, null);

        var resultado = await new ConfirmarPlanTareaAsistenteCommandHandler(Modificacion(actor, _tenantPropio))
            .Handle(new ConfirmarPlanTareaAsistenteCommand(tarea.Id, tarea.Version), CancellationToken.None);

        resultado.EsExitoso.Should().BeTrue();
        tarea.PlanConfirmadoPorActorRealUsuarioId.Should().Be(_persona);
        tarea.PlanConfirmadoComoUsuarioSimuladoId.Should().Be(simulado);
        tarea.Pasos.Single().Estado.Should().Be(EstadoPasoTareaAsistente.Confirmado);
        _unidad.Guardados.Should().Be(1);
    }

    [Fact]
    public async Task Un_rechazo_del_dominio_llega_como_resultado_y_no_se_guarda()
    {
        var tarea = new TareaAsistente(_persona, null, _tenantPropio, Domain.Auditoria.TipoViaAccesoAuditoria.Normal, null, DateTime.UtcNow);
        _repositorio.Tareas.Add(tarea);

        var resultado = await new ConfirmarPlanTareaAsistenteCommandHandler(Modificacion(ActorAuditoria.Normal(_persona), _tenantPropio))
            .Handle(new ConfirmarPlanTareaAsistenteCommand(tarea.Id, tarea.Version), CancellationToken.None);

        resultado.Error.Codigo.Should().Be("TareaAsistente.TransicionNoValida");
        _unidad.Guardados.Should().Be(0);
    }

    [Fact]
    public void Confirmar_sin_version_vista_no_pasa_la_validacion()
    {
        new ConfirmarPlanTareaAsistenteCommandValidator()
            .Validate(new ConfirmarPlanTareaAsistenteCommand(Guid.NewGuid(), Guid.Empty))
            .IsValid.Should().BeFalse();
    }

    [Theory]
    [InlineData("ninguna")]
    [InlineData("orden_que_no_existe")]
    public void Un_paso_del_plan_solo_nombra_una_orden_del_catalogo(string orden)
    {
        new PasoPlanTareaAsistenteDtoValidator()
            .Validate(new PasoPlanTareaAsistenteDto(orden, "{}", null, [], []))
            .IsValid.Should().BeFalse();
    }

    private TareaAsistente TareaPropiaConPlanListo()
    {
        var tarea = new TareaAsistente(_persona, null, _tenantPropio, Domain.Auditoria.TipoViaAccesoAuditoria.Normal, null, DateTime.UtcNow);
        tarea.GuardarPlan([new("alta_centro", """{"nombre":"Centro Norte"}""", null, [], [])], true, DateTime.UtcNow);
        _repositorio.Tareas.Add(tarea);
        return tarea;
    }

    private Task<Result<Guid>> Crear(ActorAuditoria actor, Guid? tenantOrigen, Guid? tenantObjetivo) =>
        CrearCon(actor, new CurrentUserServiceFalso(actor.ActorRealUsuarioId, tenantOrigenId: tenantOrigen), tenantObjetivo);

    private Task<Result<Guid>> CrearCon(ActorAuditoria actor, ICurrentUserService usuario, Guid? tenantObjetivo) =>
        new CrearTareaAsistenteCommandHandler(_repositorio, new ActorFijo(actor), usuario, new TenantFijo(tenantObjetivo), _unidad)
            .Handle(new CrearTareaAsistenteCommand("Alta del Centro Norte", null), CancellationToken.None);

    private ModificacionTareaAsistente Modificacion(ActorAuditoria actor, Guid tenant) =>
        new(_repositorio, new ActorFijo(actor), new CurrentUserServiceFalso(actor.ActorRealUsuarioId, tenantOrigenId: tenant), new TenantFijo(tenant), _unidad);

    private sealed class RepositorioEnMemoria : ITareaAsistenteRepository, ITareasAsistenteQueryContext
    {
        public List<TareaAsistente> Tareas { get; } = [];
        public IQueryable<TareaAsistente> TareasAsistente => new TestAsyncQueryable<TareaAsistente>(Tareas.AsQueryable());
        public IQueryable<TurnoTareaAsistente> TurnosTareaAsistente => Tareas.SelectMany(t => t.Turnos).AsQueryable();
        public IQueryable<PasoTareaAsistente> PasosTareaAsistente => Tareas.SelectMany(t => t.Pasos).AsQueryable();

        public void Agregar(TareaAsistente tarea) => Tareas.Add(tarea);

        private TareaAsistente? _rastreada;

        public Task<TareaAsistente?> ObtenerDePersonaAsync(Guid tareaId, Guid actorRealUsuarioId, CancellationToken cancellationToken) =>
            _rastreada?.Id == tareaId && _rastreada.ActorRealUsuarioId == actorRealUsuarioId
                ? Task.FromResult<TareaAsistente?>(_rastreada)
                : ObtenerActualDePersonaAsync(tareaId, actorRealUsuarioId, cancellationToken);

        public Task<TareaAsistente?> ObtenerActualDePersonaAsync(Guid tareaId, Guid actorRealUsuarioId, CancellationToken cancellationToken)
        {
            _rastreada = Tareas.FirstOrDefault(t => t.Id == tareaId && t.ActorRealUsuarioId == actorRealUsuarioId);
            return Task.FromResult(_rastreada);
        }
    }

    private sealed class UnidadDeTrabajoContada : IUnitOfWork
    {
        public int Guardados { get; private set; }

        public Task<int> SaveChangesAsync(CancellationToken cancellationToken = default)
        {
            Guardados++;
            return Task.FromResult(1);
        }
    }

    private sealed class ActorFijo(ActorAuditoria actor) : IActorAuditoria
    {
        public Task<ActorAuditoria> ObtenerAsync() => Task.FromResult(actor);
        public ActorAuditoria? ObtenerSiYaEstaResuelto() => actor;
    }

    private sealed class TenantFijo(Guid? tenantId) : ITenantActual
    {
        public Guid? TenantId => tenantId;
    }
}
