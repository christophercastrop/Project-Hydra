using CaeManager.Application.Common;
using CaeManager.Application.Tests.Clientes;
using CaeManager.Application.Visitas;
using CaeManager.Application.Visitas.Antelacion;
using CaeManager.Application.Tests.Plantillas;
using CaeManager.Application.Visitas.Commands.AnadirTrabajadorAVisita;
using CaeManager.Application.Visitas.Commands.EditarVisita;
using CaeManager.Application.Visitas.Commands.QuitarTrabajadorDeVisita;
using CaeManager.Domain.Visitas;
using FluentAssertions;
using Xunit;

namespace CaeManager.Application.Tests.Visitas;

/// <summary>
/// Añadir y quitar un Trabajador de una Visita desde el panel: la misma barrera que
/// <c>EditarVisitaCommand</c> (alcance de GESTIÓN, cancelada, concurrencia) y la regla de que una
/// Visita no se queda sin Trabajadores. Los casos de admisibilidad de Añadir usan contextos en
/// memoria. Las altas y bajas reales, con Trabajadores y RLS, se prueban en Integration
/// (<c>EditarCancelarVisitaAlcanceCarteraBajoRlsTests</c>).
/// </summary>
public class TrabajadoresDeVisitaCommandHandlerTests
{
    private static readonly DateOnly Fecha = new(2026, 1, 1);

    private sealed class VisitaTrabajadorRepositorioFalso : IVisitaTrabajadorRepository
    {
        public List<VisitaTrabajador> Filas { get; } = [];

        public Task<IReadOnlyList<VisitaTrabajador>> ObtenerPorVisitaAsync(Guid visitaId, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<VisitaTrabajador>>(Filas.Where(f => f.VisitaId == visitaId).ToList());

        public void Agregar(VisitaTrabajador visitaTrabajador) => Filas.Add(visitaTrabajador);

        public void Eliminar(VisitaTrabajador visitaTrabajador) => Filas.Remove(visitaTrabajador);
    }

    private sealed class EvaluadorFalso : IEvaluadorExpedienteVisitaService
    {
        public List<Guid> Evaluadas { get; } = [];
        public bool Fallar { get; set; }

        public Task<bool> EvaluarAsync(Guid visitaId, CancellationToken cancellationToken = default)
        {
            Evaluadas.Add(visitaId);
            if (Fallar)
                throw new InvalidOperationException(RegistroM9Visitas.Correo);
            return Task.FromResult(false);
        }

        public Task EvaluarPorDocumentoAsync(Guid documentoId, CancellationToken cancellationToken = default) => Task.CompletedTask;
    }

    private sealed class Escenario
    {
        public Domain.Centros.Centro Centro { get; } = new(Guid.NewGuid(), Guid.NewGuid(), "Nave norte");
        public Visita Visita { get; }
        public CentrosQueryContextFalso Centros { get; } = new();
        public Documentos.EmpresasQueryContextFalso Empresas { get; } = new();
        public VisitaRepositorioFalso Visitas { get; } = new();
        public VisitaTrabajadorRepositorioFalso Union { get; } = new();
        public EvaluadorFalso Evaluador { get; } = new();
        public RegistroQueCapturaTodo<AnadirTrabajadorAVisitaCommandHandler> RegistroAnadir { get; } = new();
        public RegistroQueCapturaTodo<QuitarTrabajadorDeVisitaCommandHandler> RegistroQuitar { get; } = new();
        public RegistroQueCapturaTodo<EditarVisitaCommandHandler> RegistroEditar { get; } = new();
        public UnitOfWorkFalso UnitOfWork { get; } = new();
        public AlcanceDatosServiceFalso Alcance { get; set; } = new();

        public Escenario(params Guid[] trabajadorIds)
        {
            Visita = new(Centro.Id, Fecha, Fecha.AddDays(1), null);
            Centros.ListaCentros.Add(Centro);
            Visitas.Agregar(Visita);
            foreach (var id in trabajadorIds)
                Union.Agregar(new VisitaTrabajador(Visita.Id, id));
        }

        public Task<Domain.Common.Result> QuitarAsync(Guid trabajadorId, Guid version = default) =>
            new QuitarTrabajadorDeVisitaCommandHandler(
                    Visitas, Union, Evaluador, UnitOfWork, RegistroQuitar, Alcance)
                .Handle(new QuitarTrabajadorDeVisitaCommand(Visita.Id, trabajadorId, version), CancellationToken.None);

        public Task<Domain.Common.Result> AnadirAsync(
            Guid trabajadorId, Guid version = default, TrabajadoresQueryContextFalso? trabajadores = null,
            IActorAuditoria? actor = null) =>
            new AnadirTrabajadorAVisitaCommandHandler(
                    Visitas, Union, trabajadores!, Centros, Empresas, Evaluador, UnitOfWork, RegistroAnadir, Alcance,
                    actor)
                .Handle(new AnadirTrabajadorAVisitaCommand(Visita.Id, trabajadorId, version), CancellationToken.None);

        /// <summary>
        /// «Editar visita» con la lista de Trabajadores que se indique. El contexto de Trabajadores
        /// va vacío salvo que se pase: vale para quitar o dejar igual, que no consultan a nadie nuevo.
        /// </summary>
        public Task<Domain.Common.Result> EditarAsync(
            IReadOnlyList<Guid> trabajadorIds, string? notas = null, TrabajadoresQueryContextFalso? trabajadores = null,
            IActorAuditoria? actor = null, IReadOnlyList<Guid>? trabajadorIdsAlAbrir = null) =>
            new EditarVisitaCommandHandler(
                    Visitas, Union, trabajadores ?? new TrabajadoresQueryContextFalso(), Centros, Empresas, Evaluador, UnitOfWork,
                    RegistroEditar, Alcance, actor)
                .Handle(new EditarVisitaCommand(Visita.Id, Visita.FechaInicio, Visita.FechaFin, trabajadorIds, notas,
                    TrabajadorIdsAlAbrir: trabajadorIdsAlAbrir), CancellationToken.None);

        public static AlcanceDatosServiceFalso FueraDeAlcance() => new(tieneAccesoTotal: false, centroIdsVisibles: [Guid.NewGuid()]);
    }

    // ---- Quién asignó al Trabajador (exportación de extranjeros del mes, decisión de Chris, 2026-10-20)

    private sealed class ActorFijo(ActorAuditoria actor) : IActorAuditoria
    {
        public Task<ActorAuditoria> ObtenerAsync() => Task.FromResult(actor);
        public ActorAuditoria? ObtenerSiYaEstaResuelto() => actor;
    }

    private static readonly Guid AdminTalveg = Guid.NewGuid();
    private static readonly Guid UsuarioSimulado = Guid.NewGuid();

    /// <summary>En impersonación el Actor real es quien está detrás de la Sesión Privilegiada, no el usuario simulado.</summary>
    private static ActorFijo Impersonacion() =>
        new(new ActorAuditoria(AdminTalveg, UsuarioSimulado, TipoViaAcceso.SesionPrivilegiada, Guid.NewGuid()));

    /// <summary>Un Trabajador de la Empresa del Centro de la Visita (o de otra, si se pide).</summary>
    private static (TrabajadoresQueryContextFalso Contexto, Guid Id) UnTrabajador(Escenario escenario, bool deOtraEmpresa = false)
    {
        var trabajador = Domain.Trabajadores.Trabajador.DeEmpresa(
            deOtraEmpresa ? Guid.NewGuid() : escenario.Centro.EmpresaId, "Amina", "El Idrissi", "AB1234567");
        var contexto = new TrabajadoresQueryContextFalso();
        contexto.ListaTrabajadores.Add(trabajador);
        return (contexto, trabajador.Id);
    }

    [Fact]
    public async Task Anadir_registra_el_fallo_de_evaluacion_con_el_id_de_visita()
    {
        var escenario = new Escenario(Guid.NewGuid());
        var (trabajadores, nuevo) = UnTrabajador(escenario);
        escenario.Evaluador.Fallar = true;

        (await escenario.AnadirAsync(nuevo, trabajadores: trabajadores)).EsExitoso.Should().BeTrue();

        RegistroM9Visitas.Comprobar(escenario.RegistroAnadir,
            "No se pudo evaluar el expediente documental de la visita {VisitaId}.", "VisitaId", escenario.Visita.Id, nameof(InvalidOperationException));
    }

    [Fact]
    public async Task Quitar_registra_el_fallo_de_evaluacion_con_el_id_de_visita()
    {
        var sale = Guid.NewGuid();
        var escenario = new Escenario(sale, Guid.NewGuid());
        escenario.Evaluador.Fallar = true;

        (await escenario.QuitarAsync(sale)).EsExitoso.Should().BeTrue();

        RegistroM9Visitas.Comprobar(escenario.RegistroQuitar,
            "No se pudo evaluar el expediente documental de la visita {VisitaId}.", "VisitaId", escenario.Visita.Id, nameof(InvalidOperationException));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Editar_respeta_la_cartera_y_depura_el_fallo_de_evaluacion(bool tieneElCentroEnCartera)
    {
        var trabajador = Guid.NewGuid();
        var escenario = new Escenario(trabajador);
        escenario.Evaluador.Fallar = true;
        escenario.Alcance = tieneElCentroEnCartera
            ? new AlcanceDatosServiceFalso(tieneAccesoTotal: false, centroIdsVisibles: [escenario.Centro.Id])
            : Escenario.FueraDeAlcance();

        var resultado = await escenario.EditarAsync([trabajador], notas: "Nota de prueba");

        if (!tieneElCentroEnCartera)
        {
            resultado.Error.Codigo.Should().Be("Visita.NoEncontrada");
            escenario.UnitOfWork.VecesGuardado.Should().Be(0);
            escenario.Evaluador.Evaluadas.Should().BeEmpty();
            escenario.RegistroEditar.Entradas.Should().BeEmpty();
            return;
        }

        resultado.EsExitoso.Should().BeTrue();
        RegistroM9Visitas.Comprobar(escenario.RegistroEditar,
            "No se pudo evaluar el expediente documental de la visita {VisitaId}.", "VisitaId", escenario.Visita.Id, nameof(InvalidOperationException));
    }

    [Fact]
    public async Task Anadir_guarda_como_gestor_al_Actor_real_y_no_al_usuario_simulado()
    {
        var escenario = new Escenario(Guid.NewGuid());
        var (trabajadores, nuevo) = UnTrabajador(escenario);

        (await escenario.AnadirAsync(nuevo, trabajadores: trabajadores, actor: Impersonacion())).EsExitoso.Should().BeTrue();

        var asignacion = escenario.Union.Filas.Single(f => f.TrabajadorId == nuevo);
        asignacion.GestionadoPorUsuarioId.Should().Be(AdminTalveg);
        asignacion.FechaAsignacionUtc.Should().NotBeNull();
    }

    [Fact]
    public async Task Editar_guarda_el_Actor_real_solo_en_las_asignaciones_nuevas()
    {
        var queda = Guid.NewGuid();
        var escenario = new Escenario(queda);
        var previa = escenario.Union.Filas.Single();
        var (trabajadores, nuevo) = UnTrabajador(escenario);

        (await escenario.EditarAsync([queda, nuevo], trabajadores: trabajadores, actor: Impersonacion()))
            .EsExitoso.Should().BeTrue();

        escenario.Union.Filas.Single(f => f.TrabajadorId == nuevo).GestionadoPorUsuarioId.Should().Be(AdminTalveg);
        escenario.Union.Filas.Single(f => f.TrabajadorId == queda).Should().BeSameAs(previa);
        previa.GestionadoPorUsuarioId.Should().BeNull("la asignación que ya existía conserva su gestor");
    }

    // ---- S-B-1: solo entran Trabajadores de la Empresa gestionada activa y visibles (decisión del propietario, 2026-10-28)

    [Fact]
    public async Task Anadir_rechaza_un_Trabajador_de_otra_Empresa_y_no_guarda()
    {
        var escenario = new Escenario(Guid.NewGuid());
        var (trabajadores, ajeno) = UnTrabajador(escenario, deOtraEmpresa: true);

        var resultado = await escenario.AnadirAsync(ajeno, trabajadores: trabajadores);

        resultado.Error.Codigo.Should().Be(TrabajadoresAdmisiblesEnVisita.CodigoNoAdmisible);
        escenario.Union.Filas.Should().HaveCount(1);
        escenario.UnitOfWork.VecesGuardado.Should().Be(0);
    }

    [Fact]
    public async Task Anadir_rechaza_un_Trabajador_de_la_Empresa_fuera_del_alcance_de_datos()
    {
        var escenario = new Escenario(Guid.NewGuid()) { Alcance = new AlcanceDatosServiceFalso(trabajadorIdsVisibles: [Guid.NewGuid()]) };
        var (trabajadores, fueraDeCartera) = UnTrabajador(escenario);

        var resultado = await escenario.AnadirAsync(fueraDeCartera, trabajadores: trabajadores);

        resultado.Error.Codigo.Should().Be(TrabajadoresAdmisiblesEnVisita.CodigoNoAdmisible);
        escenario.Union.Filas.Should().HaveCount(1);
    }

    [Fact]
    public async Task Anadir_admite_un_Trabajador_de_una_Subcontrata_proveedora_vigente_de_la_Empresa()
    {
        var escenario = new Escenario(Guid.NewGuid());
        var subcontrataId = Guid.NewGuid();
        escenario.Empresas.ListaRelacionesEmpresariales.Add(
            Domain.RelacionesEmpresariales.RelacionEmpresarial.Crear(subcontrataId, escenario.Centro.EmpresaId, DateTime.UtcNow));
        var trabajador = Domain.Trabajadores.Trabajador.DeSubcontrata(subcontrataId, "Iker", "Proveedor", "33445566R");
        var trabajadores = new TrabajadoresQueryContextFalso();
        trabajadores.ListaTrabajadores.Add(trabajador);

        (await escenario.AnadirAsync(trabajador.Id, trabajadores: trabajadores)).EsExitoso.Should().BeTrue();
        escenario.Union.Filas.Should().Contain(f => f.TrabajadorId == trabajador.Id);
    }

    [Fact]
    public async Task Editar_rechaza_anadir_un_Trabajador_de_otra_Empresa_pero_no_revalida_a_quien_ya_entraba()
    {
        var yaEntraba = Guid.NewGuid();
        var escenario = new Escenario(yaEntraba);
        var (trabajadores, ajeno) = UnTrabajador(escenario, deOtraEmpresa: true);

        var conAjeno = await escenario.EditarAsync([yaEntraba, ajeno], trabajadores: trabajadores);
        var sinCambios = await escenario.EditarAsync([yaEntraba], notas: "solo notas", trabajadores: trabajadores);

        conAjeno.Error.Codigo.Should().Be(TrabajadoresAdmisiblesEnVisita.CodigoNoAdmisible);
        sinCambios.EsExitoso.Should().BeTrue("quien ya entraba no se revalida: no existe en el contexto y aun así se conserva");
        escenario.Union.Filas.Select(f => f.TrabajadorId).Should().BeEquivalentTo([yaEntraba]);
    }

    // ---- Documentación gestionada: cambiar quién entra la devuelve a «Por gestionar»

    private static readonly DateTime Gestionada = new(2025, 12, 20, 9, 0, 0, DateTimeKind.Utc);

    [Fact]
    public async Task Quitar_un_trabajador_borra_la_marca_de_documentacion_gestionada()
    {
        var (sale, queda) = (Guid.NewGuid(), Guid.NewGuid());
        var escenario = new Escenario(sale, queda);
        escenario.Visita.MarcarDocumentacionGestionada(Gestionada);

        (await escenario.QuitarAsync(sale)).EsExitoso.Should().BeTrue();

        escenario.Visita.DocumentacionGestionada.Should().BeFalse();
    }

    [Fact]
    public async Task Quitar_a_quien_ya_no_entra_no_borra_la_marca()
    {
        var escenario = new Escenario(Guid.NewGuid(), Guid.NewGuid());
        escenario.Visita.MarcarDocumentacionGestionada(Gestionada);

        (await escenario.QuitarAsync(Guid.NewGuid())).EsFallido.Should().BeTrue();

        escenario.Visita.DocumentacionGestionada.Should().BeTrue("no cambió quién entra");
    }

    [Fact]
    public async Task Editar_la_visita_quitando_un_trabajador_borra_la_marca()
    {
        var (sale, queda) = (Guid.NewGuid(), Guid.NewGuid());
        var escenario = new Escenario(sale, queda);
        escenario.Visita.MarcarDocumentacionGestionada(Gestionada);

        (await escenario.EditarAsync([queda])).EsExitoso.Should().BeTrue();

        escenario.Union.Filas.Select(f => f.TrabajadorId).Should().BeEquivalentTo([queda]);
        escenario.Visita.DocumentacionGestionada.Should().BeFalse(
            "«Editar visita» cambia quién entra igual que el panel: la misma regla");
    }

    [Fact]
    public async Task Editar_la_visita_sin_cambiar_los_trabajadores_conserva_la_marca()
    {
        var (uno, otro) = (Guid.NewGuid(), Guid.NewGuid());
        var escenario = new Escenario(uno, otro);
        escenario.Visita.MarcarDocumentacionGestionada(Gestionada);

        (await escenario.EditarAsync([otro, uno], notas: "solo cambian las notas")).EsExitoso.Should().BeTrue();

        escenario.Visita.Notas.Should().Be("solo cambian las notas");
        escenario.Visita.DocumentacionGestionadaEnUtc.Should().Be(Gestionada);
    }

    [Fact]
    public async Task Editar_conserva_un_vinculo_omitido_al_abrir_aunque_ahora_sea_visible()
    {
        var (omitidoAlAbrir, desmarcado, queda) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        var escenario = new Escenario(omitidoAlAbrir, desmarcado, queda);

        var resultado = await escenario.EditarAsync([queda], trabajadorIdsAlAbrir: [desmarcado, queda]);

        resultado.EsExitoso.Should().BeTrue();
        escenario.Union.Filas.Select(f => f.TrabajadorId).Should().BeEquivalentTo([omitidoAlAbrir, queda]);
    }

    [Fact]
    public async Task Editar_devuelve_exito_y_conserva_al_Trabajador_desmarcado_que_dejo_de_ser_visible()
    {
        var (desmarcado, queda) = (Guid.NewGuid(), Guid.NewGuid());
        var escenario = new Escenario(desmarcado, queda);
        escenario.Alcance = new AlcanceDatosServiceFalso(tieneAccesoTotal: false,
            centroIdsParaGestion: [escenario.Centro.Id], trabajadorIdsVisibles: [queda]);
        escenario.Visita.MarcarDocumentacionGestionada(Gestionada);

        var resultado = await escenario.EditarAsync([queda], notas: "editada", trabajadorIdsAlAbrir: [desmarcado, queda]);

        resultado.EsExitoso.Should().BeTrue();
        escenario.Union.Filas.Select(f => f.TrabajadorId).Should().BeEquivalentTo([desmarcado, queda]);
        escenario.Visita.Notas.Should().Be("editada");
        escenario.Visita.DocumentacionGestionadaEnUtc.Should().Be(Gestionada);
        escenario.UnitOfWork.VecesGuardado.Should().Be(1);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Editar_con_seleccion_vacia_exige_que_quede_al_menos_un_vinculo(bool trabajadorVisible)
    {
        var unico = Guid.NewGuid();
        var escenario = new Escenario(unico);
        escenario.Alcance = new AlcanceDatosServiceFalso(tieneAccesoTotal: false,
            centroIdsParaGestion: [escenario.Centro.Id], trabajadorIdsVisibles: trabajadorVisible ? [unico] : []);
        escenario.Visita.MarcarDocumentacionGestionada(Gestionada);

        var comando = new EditarVisitaCommand(escenario.Visita.Id, Fecha, Fecha, [], "editada");
        new EditarVisitaCommandValidator().Validate(comando).IsValid.Should().BeTrue();
        var resultado = await escenario.EditarAsync([], notas: "editada");

        resultado.EsExitoso.Should().Be(!trabajadorVisible);
        escenario.Union.Filas.Select(f => f.TrabajadorId).Should().Equal(unico);
        escenario.Visita.DocumentacionGestionadaEnUtc.Should().Be(Gestionada);
        if (trabajadorVisible)
        {
            resultado.Error.Codigo.Should().Be(QuitarTrabajadorDeVisitaCommandHandler.CodigoUltimoTrabajador);
            escenario.Visita.Notas.Should().BeNull();
            escenario.UnitOfWork.VecesGuardado.Should().Be(0);
        }
        else
        {
            escenario.Visita.Notas.Should().Be("editada");
            escenario.UnitOfWork.VecesGuardado.Should().Be(1);
        }
    }

    [Fact]
    public async Task Quitar_saca_al_trabajador_guarda_y_reevalua_el_expediente()
    {
        var (sale, queda) = (Guid.NewGuid(), Guid.NewGuid());
        var escenario = new Escenario(sale, queda);
        var versionAntes = escenario.Visita.Version;

        var resultado = await escenario.QuitarAsync(sale);

        resultado.EsExitoso.Should().BeTrue();
        escenario.Visita.Version.Should().NotBe(versionAntes,
            "quitar cambia la Visita: sin versión nueva, un «Editar visita» abierto antes guardaría encima sin conflicto");
        escenario.Union.Filas.Select(f => f.TrabajadorId).Should().BeEquivalentTo([queda]);
        escenario.UnitOfWork.VecesGuardado.Should().Be(1);
        escenario.Evaluador.Evaluadas.Should().BeEquivalentTo([escenario.Visita.Id]);
    }

    [Fact]
    public async Task Quitar_al_ultimo_trabajador_se_rechaza_y_no_guarda()
    {
        var unico = Guid.NewGuid();
        var escenario = new Escenario(unico);

        var resultado = await escenario.QuitarAsync(unico);

        resultado.EsFallido.Should().BeTrue();
        resultado.Error.Codigo.Should().Be(QuitarTrabajadorDeVisitaCommandHandler.CodigoUltimoTrabajador,
            "es la misma regla que al editar: una Visita conserva al menos un vínculo guardado");
        escenario.Union.Filas.Should().HaveCount(1);
        escenario.UnitOfWork.VecesGuardado.Should().Be(0);
    }

    [Fact]
    public async Task Quitar_a_quien_ya_no_entra_devuelve_no_encontrado_sin_guardar()
    {
        var escenario = new Escenario(Guid.NewGuid(), Guid.NewGuid());
        var versionAntes = escenario.Visita.Version;

        var resultado = await escenario.QuitarAsync(Guid.NewGuid());

        resultado.EsFallido.Should().BeTrue();
        resultado.Error.Codigo.Should().Be("Visita.TrabajadorNoEncontrado");
        escenario.Union.Filas.Should().HaveCount(2);
        escenario.UnitOfWork.VecesGuardado.Should().Be(0);
        escenario.Visita.Version.Should().Be(versionAntes, "sin cambio no hay versión nueva");
    }

    [Fact]
    public async Task Anadir_a_quien_ya_entra_y_sigue_siendo_admisible_es_exito_sin_duplicar_ni_guardar()
    {
        var escenario = new Escenario();
        var (trabajadores, yaEntra) = UnTrabajador(escenario);
        escenario.Union.Agregar(new VisitaTrabajador(escenario.Visita.Id, yaEntra));

        var resultado = await escenario.AnadirAsync(yaEntra, trabajadores: trabajadores);

        resultado.EsExitoso.Should().BeTrue();
        escenario.Union.Filas.Should().HaveCount(1);
        escenario.UnitOfWork.VecesGuardado.Should().Be(0);
    }

    [Fact]
    public async Task Anadir_a_un_Trabajador_ya_vinculado_fuera_de_cartera_responde_como_si_no_existiera()
    {
        var escenario = new Escenario();
        var (trabajadores, fueraDeCartera) = UnTrabajador(escenario);
        var asignacion = new VisitaTrabajador(escenario.Visita.Id, fueraDeCartera);
        escenario.Union.Agregar(asignacion);
        var idInexistente = Guid.NewGuid();
        escenario.Alcance = new AlcanceDatosServiceFalso(tieneAccesoTotal: false,
            centroIdsParaGestion: [escenario.Centro.Id], trabajadorIdsVisibles: [idInexistente]);
        var versionAntes = escenario.Visita.Version;

        var existente = await escenario.AnadirAsync(fueraDeCartera, trabajadores: trabajadores);
        var inexistente = await escenario.AnadirAsync(idInexistente, trabajadores: trabajadores);

        inexistente.Error.Codigo.Should().Be(TrabajadoresAdmisiblesEnVisita.CodigoNoAdmisible);
        existente.EsFallido.Should().BeTrue();
        existente.Error.Should().Be(inexistente.Error);
        escenario.Union.Filas.Should().ContainSingle().Which.Should().BeSameAs(asignacion);
        escenario.Visita.Version.Should().Be(versionAntes);
        escenario.UnitOfWork.VecesGuardado.Should().Be(0);
        escenario.Evaluador.Evaluadas.Should().BeEmpty();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Fuera_del_alcance_de_gestion_responde_no_encontrada_y_no_toca_nada(bool anadir)
    {
        var (uno, dos) = (Guid.NewGuid(), Guid.NewGuid());
        var escenario = new Escenario(uno, dos) { Alcance = Escenario.FueraDeAlcance() };

        // Con versión desfasada: el alcance va antes que la concurrencia, para no confirmar que existe.
        var resultado = anadir
            ? await escenario.AnadirAsync(Guid.NewGuid(), version: Guid.NewGuid())
            : await escenario.QuitarAsync(uno, version: Guid.NewGuid());

        resultado.Error.Codigo.Should().Be("Visita.NoEncontrada");
        escenario.Union.Filas.Should().HaveCount(2);
        escenario.UnitOfWork.VecesGuardado.Should().Be(0);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Con_alcance_de_lectura_sin_alcance_de_gestion_no_se_cambia(bool anadir)
    {
        var (uno, dos) = (Guid.NewGuid(), Guid.NewGuid());
        var escenario = new Escenario(uno, dos);
        escenario.Alcance = new AlcanceDatosServiceFalso(
            tieneAccesoTotal: false, centroIdsVisibles: [escenario.Visita.CentroId], centroIdsParaGestion: []);

        var resultado = anadir ? await escenario.AnadirAsync(Guid.NewGuid()) : await escenario.QuitarAsync(uno);

        resultado.Error.Codigo.Should().Be("Visita.NoEncontrada");
        escenario.Union.Filas.Should().HaveCount(2);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Una_visita_cancelada_no_cambia_de_trabajadores(bool anadir)
    {
        var (uno, dos) = (Guid.NewGuid(), Guid.NewGuid());
        var escenario = new Escenario(uno, dos);
        escenario.Visita.Cancelar(DateTime.UtcNow, null);

        var resultado = anadir ? await escenario.AnadirAsync(Guid.NewGuid()) : await escenario.QuitarAsync(uno);

        resultado.Error.Codigo.Should().Be("Visita.Cancelada");
        escenario.Union.Filas.Should().HaveCount(2);
        escenario.UnitOfWork.VecesGuardado.Should().Be(0);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Una_version_desfasada_se_rechaza_por_concurrencia(bool anadir)
    {
        var (uno, dos) = (Guid.NewGuid(), Guid.NewGuid());
        var escenario = new Escenario(uno, dos);

        var resultado = anadir
            ? await escenario.AnadirAsync(Guid.NewGuid(), version: Guid.NewGuid())
            : await escenario.QuitarAsync(uno, version: Guid.NewGuid());

        resultado.Error.Codigo.Should().Be(CaeManager.Application.Common.ConcurrenciaOptimista.CodigoConflicto);
        escenario.Union.Filas.Should().HaveCount(2);
        escenario.UnitOfWork.VecesGuardado.Should().Be(0);
    }
}
