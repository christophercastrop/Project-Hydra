using CaeManager.Application.Asignaciones.Commands.CrearAsignaciones;
using CaeManager.Application.Common;
using CaeManager.Application.Tests.Asignaciones;
using CaeManager.Application.Tests.Clientes;
using CaeManager.Application.Tests.Common;
using CaeManager.Application.Tests.Comunicaciones;
using CaeManager.Application.Tests.Documentos;
using CaeManager.Application.Tests.Gestiones;
using CaeManager.Application.Tests.Plantillas;
using CaeManager.Application.Visitas;
using CaeManager.Application.Visitas.AltaDeVisita;
using CaeManager.Application.Visitas.Antelacion;
using CaeManager.Application.Visitas.Commands.CrearVisita;
using CaeManager.Application.Visitas.PaqueteDocumental;
using CaeManager.Application.Visitas.Queries.ObtenerPlanAltaVisita;
using CaeManager.Domain.Asignaciones;
using CaeManager.Domain.Centros;
using CaeManager.Domain.Common;
using CaeManager.Domain.Comunicaciones;
using CaeManager.Domain.Trabajadores;
using CaeManager.Domain.Visitas;
using FluentAssertions;
using MediatR;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;
using CurrentUserServiceFalso = CaeManager.Application.Tests.CurrentUserServiceFalso;

namespace CaeManager.Application.Tests.Visitas;

/// <summary>
/// Crear una Visita con <c>AsignarYCrearGestiones</c> (decisión de Chris, 2026-11-19): en un solo guardado, la Visita, la
/// Asignación Trabajador–Centro de quien no la tenía y las Gestiones del plan. La seguridad no se relaja: el Centro dentro
/// de la Asignación de Cartera, los Trabajadores admisibles (Empresa del Centro o Subcontrata vigente, dentro del Tenant), la
/// autoridad para asignar y todo releído bajo el candado. Cualquier rechazo deja la Visita sin crear.
/// </summary>
public class CrearVisitaQueAsignaYCreaGestionesTests
{
    private static readonly DateOnly Inicio = new(2026, 12, 1);
    private static readonly DateOnly Fin = new(2026, 12, 10);

    private readonly Guid _clienteDeMiCartera = Guid.NewGuid();
    private readonly Centro _centro;
    private readonly Trabajador _asignada;
    private readonly Trabajador _sinAsignar;
    private readonly Trabajador _deOtraEmpresa;
    private readonly Guid _tipoFormacion = Guid.NewGuid();

    private readonly CentrosQueryContextFalso _centros = new();
    private readonly TrabajadoresQueryContextFalso _trabajadores = new();
    private readonly EmpresasQueryContextFalso _empresas = new();
    private readonly VisitaRepositorioFalso _visitas = new();
    private readonly VisitaTrabajadoresFalsos _visitaTrabajadores = new();
    private readonly AsignacionRepositorioFalso _asignaciones = new();
    private readonly GestionRepositorioFalso _gestiones = new();
    private readonly AltaAcreditacionesPlataformaServiceFalso _altaAcreditaciones = new();
    private readonly SerializacionAltasAcreditacionEmpresaFalsa _serializacion = new();
    private readonly UnitOfWorkFalso _unitOfWork = new();

    public CrearVisitaQueAsignaYCreaGestionesTests()
    {
        _centro = new Centro(_clienteDeMiCartera, Guid.NewGuid(), "Planta norte");
        _asignada = Trabajador.DeEmpresa(_centro.EmpresaId, "Ana", "García", "12345678Z");
        _sinAsignar = Trabajador.DeEmpresa(_centro.EmpresaId, "Bruno", "Pérez", "87654321X");
        _deOtraEmpresa = Trabajador.DeEmpresa(Guid.NewGuid(), "Carla", "Ajena", "11223344B");
        _centros.ListaCentros.Add(_centro);
        _trabajadores.ListaTrabajadores.AddRange([_asignada, _sinAsignar, _deOtraEmpresa]);
        _asignaciones.Agregar(new Asignacion(_asignada.Id, _centro.Id, new DateOnly(2026, 1, 1)));
    }

    private AlcanceDatosServiceFalso AlcanceDeMiCartera() =>
        new(tieneAccesoTotal: false, clienteIdsVisibles: [_clienteDeMiCartera], centroIdsVisibles: [_centro.Id]);

    private readonly ComunicacionesQueryContextFalso _comunicaciones = new();
    private readonly ConversacionRepositorioFalso _guardadas = new();
    private readonly SugerenciaVisitaCorreoRepositorioFalso _sugerencias = new();
    private readonly List<DestinoPaqueteVisita> _destinosDelPaquete = [];
    private readonly PublisherFalso _publicador = new();

    /// <summary>Por qué lo guardado ya no es el destino autorizado, o null si lo sigue siendo.</summary>
    private Func<string?> _motivoParaNoUsarDestino = () => null;

    private int _vecesComprobadoElDestino;

    private PlanFalso Plan(bool sinSolapadas = false) => new(_asignaciones, _trabajadores.ListaTrabajadores, _tipoFormacion, sinSolapadas);

    private CrearVisitaCommandHandler Handler(
        IAlcanceDatosService? alcance = null, IAutoridadAsignacionesService? autoridad = null, IInvalidadorAlcance? invalidador = null,
        bool sinServicioDeAlta = false, bool planSinSolapadas = false,
        ILogger<CrearVisitaCommandHandler>? registro = null, bool fallarDespuesDeGuardar = false)
    {
        alcance ??= AlcanceDeMiCartera();
        var alta = new AltaDeVisitaConAsignaciones(
            Plan(planSinSolapadas), autoridad ?? new AutoridadFalsa(), _asignaciones, _gestiones, _altaAcreditaciones, _serializacion,
            invalidador ?? new InvalidadorQueNoHaceNada(), _unitOfWork, _visitas);

        return new CrearVisitaCommandHandler(
            _visitas, _visitaTrabajadores, _centros, _trabajadores, _empresas, _sugerencias,
            _comunicaciones, new PaqueteQueNoEnvia(
                _destinosDelPaquete,
                () =>
                {
                    _vecesComprobadoElDestino++;
                    return _motivoParaNoUsarDestino();
                },
                fallarDespuesDeGuardar),
            fallarDespuesDeGuardar ? new RegistroM9Visitas.EvaluadorQueFalla() : new EvaluadorQueNoSella(),
            new CurrentUserServiceFalso(Guid.NewGuid()),
            fallarDespuesDeGuardar ? new PublicadorQueFalla() : _publicador, _unitOfWork,
            registro ?? NullLogger<CrearVisitaCommandHandler>.Instance, alcance, _guardadas, new DescarteCambiosPendientesFalso(), actorAuditoria: null,
            altaConAsignaciones: sinServicioDeAlta ? null : alta);
    }

    private CrearVisitaCommand Crear(IReadOnlyList<Guid> trabajadorIds, bool asignar = true) =>
        new(_centro.Id, Inicio, Fin, trabajadorIds, Notas: null, AsignarYCrearGestiones: asignar);

    private void NadaCreado()
    {
        _visitas.Visitas.Should().BeEmpty();
        _visitaTrabajadores.Agregadas.Should().BeEmpty();
        _asignaciones.Asignaciones.Should().ContainSingle("solo queda la Asignación sembrada de Ana");
        _gestiones.Gestiones.Should().BeEmpty();
        _unitOfWork.VecesGuardado.Should().Be(0);
    }

    [Fact]
    public async Task Asigna_al_Trabajador_sin_Asignacion_y_crea_las_Gestiones_del_plan_en_un_solo_guardado()
    {
        var resultado = await Handler().Handle(Crear([_asignada.Id, _sinAsignar.Id]), CancellationToken.None);

        resultado.EsExitoso.Should().BeTrue(resultado.EsFallido ? resultado.Error.Codigo : "");
        _visitas.Visitas.Should().ContainSingle().Which.Id.Should().Be(resultado.Valor);
        _visitaTrabajadores.Agregadas.Select(v => v.TrabajadorId).Should().BeEquivalentTo([_asignada.Id, _sinAsignar.Id]);

        var nueva = _asignaciones.Asignaciones.Should().ContainSingle(a => a.TrabajadorId == _sinAsignar.Id).Subject;
        nueva.CentroId.Should().Be(_centro.Id);
        nueva.FechaBaja.Should().BeNull();
        _asignaciones.Asignaciones.Count(a => a.TrabajadorId == _asignada.Id).Should().Be(1, "Ana ya estaba asignada");
        _altaAcreditaciones.Recibidas.Should().ContainSingle().Which.Asignaciones.Should().Equal(nueva);

        _gestiones.Gestiones.Select(g => (g.TrabajadorId, g.CentroId, g.TipoDocumentoId)).Should().BeEquivalentTo(
            [(_asignada.Id, _centro.Id, _tipoFormacion), (_sinAsignar.Id, _centro.Id, _tipoFormacion)]);
        _serializacion.Llamadas.Should().Be(1);
        _unitOfWork.VecesGuardado.Should().Be(1);
    }

    [Fact]
    public async Task Sin_AsignarYCrearGestiones_crea_la_Visita_como_antes_sin_asignar_ni_crear_Gestiones()
    {
        var resultado = await Handler().Handle(Crear([_sinAsignar.Id], asignar: false), CancellationToken.None);

        resultado.EsExitoso.Should().BeTrue();
        _visitas.Visitas.Should().ContainSingle();
        _asignaciones.Asignaciones.Should().ContainSingle();
        _gestiones.Gestiones.Should().BeEmpty();
        _serializacion.Llamadas.Should().Be(0);
    }

    [Fact]
    public async Task Un_usuario_fuera_de_la_cartera_del_Centro_no_crea_nada_y_se_le_responde_como_si_no_existiera()
    {
        var fueraDeCartera = new AlcanceDatosServiceFalso(tieneAccesoTotal: false, clienteIdsVisibles: [Guid.NewGuid()]);

        var resultado = await Handler(alcance: fueraDeCartera).Handle(Crear([_sinAsignar.Id]), CancellationToken.None);

        resultado.EsFallido.Should().BeTrue();
        resultado.Error.Codigo.Should().Be("Visita.CentroNoEncontrado");
        NadaCreado();
    }

    [Fact]
    public async Task Un_Trabajador_de_otra_Empresa_no_se_asigna_y_la_Visita_no_se_crea()
    {
        var resultado = await Handler().Handle(Crear([_sinAsignar.Id, _deOtraEmpresa.Id]), CancellationToken.None);

        resultado.EsFallido.Should().BeTrue();
        resultado.Error.Should().Be(TrabajadoresAdmisiblesEnVisita.NoAdmisible(varios: true));
        NadaCreado();
    }

    [Fact]
    public async Task Un_Trabajador_de_otro_Tenant_no_se_asigna_y_la_Visita_no_se_crea()
    {
        // Otro Tenant: el filtro de consulta y la RLS no lo devuelven, así que para este Tenant su Id no existe.
        var deOtroTenant = Guid.NewGuid();

        var resultado = await Handler().Handle(Crear([_sinAsignar.Id, deOtroTenant]), CancellationToken.None);

        resultado.EsFallido.Should().BeTrue();
        NadaCreado();
    }

    [Fact]
    public async Task Si_la_Asignacion_de_Cartera_se_revoca_mientras_espera_el_candado_no_crea_nada()
    {
        var alcance = new AlcanceMemoizadoFalso(AlcanceDeMiCartera());
        _serializacion.AlTomarElCandado = alcance.Revocar;

        var resultado = await Handler(alcance: alcance, invalidador: alcance).Handle(Crear([_sinAsignar.Id]), CancellationToken.None);

        resultado.Error.Codigo.Should().Be("Visita.CentroNoEncontrado", "la misma respuesta que fuera del candado: «no existe»");
        alcance.Invalidaciones.Should().BeGreaterThan(0);
        NadaCreado();
    }

    [Fact]
    public async Task Si_la_cartera_se_revoca_mientras_espera_el_candado_el_solape_no_cambia_la_respuesta_de_no_existe()
    {
        // Quien perdió el Centro no debe distinguir, por el código de error, si allí había una Asignación cerrada que solapa.
        var cerrada = new Asignacion(_sinAsignar.Id, _centro.Id, DiaDeNegocio.Hoy().AddDays(-5));
        cerrada.DarDeBaja(DiaDeNegocio.Hoy().AddDays(1));
        _asignaciones.Agregar(cerrada);
        var alcance = new AlcanceMemoizadoFalso(AlcanceDeMiCartera());
        _serializacion.AlTomarElCandado = alcance.Revocar;

        var resultado = await Handler(alcance: alcance, invalidador: alcance).Handle(Crear([_sinAsignar.Id]), CancellationToken.None);

        resultado.Error.Codigo.Should().Be("Visita.CentroNoEncontrado");
        _visitas.Visitas.Should().BeEmpty();
        _gestiones.Gestiones.Should().BeEmpty();
        _unitOfWork.VecesGuardado.Should().Be(0);
    }

    [Fact]
    public async Task Si_la_cartera_se_revoca_mientras_espera_el_candado_la_falta_de_autoridad_no_cambia_la_respuesta_de_no_existe()
    {
        var alcance = new AlcanceMemoizadoFalso(AlcanceDeMiCartera());
        var autoridad = new AutoridadFalsa();
        _serializacion.AlTomarElCandado = () => { alcance.Revocar(); autoridad.SobreCentro = false; };

        var resultado = await Handler(alcance: alcance, autoridad: autoridad, invalidador: alcance)
            .Handle(Crear([_sinAsignar.Id]), CancellationToken.None);

        resultado.Error.Codigo.Should().Be("Visita.CentroNoEncontrado");
        NadaCreado();
    }

    [Fact]
    public async Task Sin_autoridad_sobre_el_Trabajador_que_hay_que_asignar_rechaza_la_Visita()
    {
        var resultado = await Handler(autoridad: new AutoridadFalsa { SobreTrabajador = false })
            .Handle(Crear([_sinAsignar.Id]), CancellationToken.None);

        resultado.Error.Codigo.Should().Be(AltaDeVisitaConAsignaciones.CodigoSinAutoridad);
        NadaCreado();
    }

    [Fact]
    public async Task Sin_autoridad_sobre_el_Centro_rechaza_la_Visita()
    {
        var resultado = await Handler(autoridad: new AutoridadFalsa { SobreCentro = false })
            .Handle(Crear([_sinAsignar.Id]), CancellationToken.None);

        resultado.Error.Codigo.Should().Be(AltaDeVisitaConAsignaciones.CodigoSinAutoridad);
        NadaCreado();
    }

    [Fact]
    public async Task Sin_nadie_que_asignar_no_pide_autoridad_para_asignar()
    {
        var resultado = await Handler(autoridad: new AutoridadFalsa { SobreCentro = false, SobreTrabajador = false })
            .Handle(Crear([_asignada.Id]), CancellationToken.None);

        resultado.EsExitoso.Should().BeTrue();
        _gestiones.Gestiones.Should().ContainSingle();
    }

    [Fact]
    public async Task Una_Asignacion_cerrada_que_se_solapa_con_hoy_rechaza_la_Visita()
    {
        var cerrada = new Asignacion(_sinAsignar.Id, _centro.Id, DiaDeNegocio.Hoy().AddDays(-5));
        cerrada.DarDeBaja(DiaDeNegocio.Hoy().AddDays(1));
        _asignaciones.Agregar(cerrada);

        var resultado = await Handler().Handle(Crear([_asignada.Id, _sinAsignar.Id]), CancellationToken.None);

        resultado.Error.Codigo.Should().Be(AltaDeVisitaConAsignaciones.CodigoSolape);
        resultado.Error.Mensaje.Should().NotContain("Bruno", "el rechazo por solape no nombra a nadie: quiénes son lo dice la vista previa");
        _visitas.Visitas.Should().BeEmpty();
        _gestiones.Gestiones.Should().BeEmpty();
        _unitOfWork.VecesGuardado.Should().Be(0);
    }

    [Fact]
    public async Task Si_el_plan_no_marca_el_solape_el_repositorio_lo_para_igual()
    {
        // Cinturón: el plan y DEC-19 separados (aquí, un plan que no calcula Solapadas) no dejan pasar el alta.
        var cerrada = new Asignacion(_sinAsignar.Id, _centro.Id, DiaDeNegocio.Hoy().AddDays(-5));
        cerrada.DarDeBaja(DiaDeNegocio.Hoy().AddDays(1));
        _asignaciones.Agregar(cerrada);

        var resultado = await Handler(planSinSolapadas: true).Handle(Crear([_sinAsignar.Id]), CancellationToken.None);

        resultado.Error.Codigo.Should().Be(AltaDeVisitaConAsignaciones.CodigoSolape);
        _visitas.Visitas.Should().BeEmpty();
        _gestiones.Gestiones.Should().BeEmpty();
    }

    [Fact]
    public async Task Un_reintento_tras_un_COMMIT_confirmado_no_duplica_la_Visita_ni_lo_que_creo()
    {
        // La estrategia de reintentos repite la operación cuando el primer intento confirmó pero se comunicó como un error
        // transitorio. Sin reconocer la Visita ya confirmada, el reintento crearía otra con otro Id.
        _serializacion.AntesDeReintentarTrasConfirmar = () => { };

        var resultado = await Handler().Handle(Crear([_asignada.Id, _sinAsignar.Id]), CancellationToken.None);

        resultado.EsExitoso.Should().BeTrue(resultado.EsFallido ? resultado.Error.Codigo : "");
        _visitas.Visitas.Should().ContainSingle().Which.Id.Should().Be(resultado.Valor);
        _visitaTrabajadores.Agregadas.Should().HaveCount(2);
        _asignaciones.Asignaciones.Count(a => a.TrabajadorId == _sinAsignar.Id).Should().Be(1);
        _gestiones.Gestiones.Should().HaveCount(2);
        _unitOfWork.VecesGuardado.Should().Be(1, "el reintento no vuelve a escribir");
    }

    [Fact]
    public async Task Un_cambio_de_trabajadores_tras_confirmar_no_duplica_la_visita_sin_sugerencia_al_reintentar()
    {
        _serializacion.AntesDeReintentarTrasConfirmar = () =>
            _visitas.Visitas.Single().RegistrarCambioDeTrabajadores();

        var resultado = await Handler().Handle(Crear([_asignada.Id, _sinAsignar.Id]), CancellationToken.None);

        resultado.EsExitoso.Should().BeTrue(resultado.EsFallido ? resultado.Error.Codigo : "");
        _visitas.Visitas.Should().ContainSingle().Which.Id.Should().Be(resultado.Valor);
        _visitaTrabajadores.Agregadas.Should().HaveCount(2);
        _unitOfWork.VecesGuardado.Should().Be(1);
    }

    [Fact]
    public async Task Un_reintento_tras_un_intento_que_no_llego_a_confirmarse_lo_crea_todo_de_nuevo_una_sola_vez()
    {
        // El otro lado de la idempotencia: si el primer intento se deshizo (la Visita no está en la base), el reintento no
        // puede dar por bueno lo que recuerda en memoria. Se simula el rollback vaciando lo que el intento escribió.
        _serializacion.AntesDeReintentarTrasConfirmar = () =>
        {
            _visitas.Visitas.Clear();
            _visitaTrabajadores.Agregadas.Clear();
            _asignaciones.Asignaciones.RemoveAll(a => a.TrabajadorId == _sinAsignar.Id);
            _altaAcreditaciones.Recibidas.Clear();
            _gestiones.Gestiones.Clear();
        };

        var resultado = await Handler().Handle(Crear([_asignada.Id, _sinAsignar.Id]), CancellationToken.None);

        resultado.EsExitoso.Should().BeTrue(resultado.EsFallido ? resultado.Error.Codigo : "");
        _visitas.Visitas.Should().ContainSingle().Which.Id.Should().Be(resultado.Valor);
        _visitaTrabajadores.Agregadas.Should().HaveCount(2);
        _asignaciones.Asignaciones.Count(a => a.TrabajadorId == _sinAsignar.Id).Should().Be(1);
        _altaAcreditaciones.Recibidas.Should().ContainSingle();
        _gestiones.Gestiones.Should().HaveCount(2);
        _unitOfWork.VecesGuardado.Should().Be(2, "el reintento vuelve a escribir lo que el primer intento no confirmó");
    }

    [Fact]
    public async Task Un_Trabajador_que_deja_de_ser_admisible_mientras_espera_el_candado_rechaza_la_Visita()
    {
        // La Asignación de Cartera deja de alcanzar a Bruno (y solo a él) mientras se espera: el Centro sigue en cartera.
        AlcanceDatosServiceFalso Cartera(params Guid[] trabajadores) =>
            new(tieneAccesoTotal: false, clienteIdsVisibles: [_clienteDeMiCartera], trabajadorIdsVisibles: trabajadores,
                centroIdsVisibles: [_centro.Id]);
        var alcance = new AlcanceMemoizadoFalso(Cartera(_asignada.Id, _sinAsignar.Id));
        _serializacion.AlTomarElCandado = () => alcance.Sustituir(Cartera(_asignada.Id));

        var resultado = await Handler(alcance: alcance, invalidador: alcance)
            .Handle(Crear([_asignada.Id, _sinAsignar.Id]), CancellationToken.None);

        resultado.Error.Should().Be(TrabajadoresAdmisiblesEnVisita.NoAdmisible(varios: true));
        NadaCreado();
    }

    [Fact]
    public async Task La_autoridad_para_asignar_se_evalua_dentro_del_candado()
    {
        var autoridad = new AutoridadFalsa();
        _serializacion.AlTomarElCandado = () => autoridad.SobreTrabajador = false;

        var resultado = await Handler(autoridad: autoridad).Handle(Crear([_sinAsignar.Id]), CancellationToken.None);

        resultado.Error.Codigo.Should().Be(AltaDeVisitaConAsignaciones.CodigoSinAutoridad);
        NadaCreado();
    }

    [Fact]
    public async Task Con_una_sugerencia_las_Gestiones_se_enlazan_al_mensaje_del_que_nacio_la_Visita()
    {
        var (conversacion, mensajeId, sugerencia) = SembrarSugerencia();

        var resultado = await Handler().Handle(
            Crear([_asignada.Id, _sinAsignar.Id]) with { SugerenciaVisitaCorreoId = sugerencia.Id }, CancellationToken.None);

        resultado.EsExitoso.Should().BeTrue(resultado.EsFallido ? resultado.Error.Codigo : "");
        var visita = _visitas.Visitas.Should().ContainSingle().Subject;
        visita.ConversacionOrigenId.Should().Be(conversacion.Id);
        _gestiones.Gestiones.Should().HaveCount(2).And.OnlyContain(g => g.MensajeOrigenId == mensajeId);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task El_destino_del_paquete_es_el_que_autorizo_el_intento_que_se_confirmo(bool confirmoElPrimero)
    {
        // Entre los dos intentos, otra persona reasigna la Conversación a otro Cliente empresarial que quien crea la Visita
        // también alcanza. Si el primero no se confirmó, el segundo autoriza de nuevo: el Centro ya no es de ese Cliente empresarial y
        // no se crea ni se envía nada sin decirlo.
        var otroCliente = Guid.NewGuid();
        var (conversacion, _, sugerencia) = SembrarSugerencia();
        _serializacion.AntesDeReintentarTrasConfirmar = () =>
        {
            conversacion.AsignarCliente(otroCliente);
            if (confirmoElPrimero) return;
            DeshacerLaResolucion();
            _visitas.Visitas.Clear();
            _visitaTrabajadores.Agregadas.Clear();
            _gestiones.Gestiones.Clear();
        };
        var alcance = new AlcanceDatosServiceFalso(
            tieneAccesoTotal: false, clienteIdsVisibles: [_clienteDeMiCartera, otroCliente], centroIdsVisibles: [_centro.Id]);

        var resultado = await Handler(alcance: alcance).Handle(
            Crear([_asignada.Id]) with { SugerenciaVisitaCorreoId = sugerencia.Id }, CancellationToken.None);

        if (!confirmoElPrimero)
        {
            resultado.Error.Codigo.Should().Be(CrearVisitaCommandHandler.CodigoCentroDeOtroCliente);
            _destinosDelPaquete.Should().BeEmpty();
            _visitas.Visitas.Should().BeEmpty();
            _unitOfWork.VecesGuardado.Should().Be(1, "solo escribió el primer intento, que se deshizo");
            return;
        }

        resultado.EsExitoso.Should().BeTrue(resultado.EsFallido ? resultado.Error.Codigo : "");
        _destinosDelPaquete.Should().Equal(new DestinoPaqueteVisita(
            conversacion.Id, _clienteDeMiCartera, EmpresaId: null, ConexionIntegracionId: null, sugerencia.MensajeId));
        _sugerencias.Sugerencias.Should().ContainSingle().Which.Resuelta.Should().BeTrue("la resuelve el intento que se confirmó");
        _unitOfWork.VecesGuardado.Should().Be(1, "el reintento reconoce la Visita ya confirmada y no vuelve a escribir");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Un_reintento_con_la_Conversacion_cambiada_solo_crea_la_Visita_si_ya_no_la_alcanza(bool fueraDeAlcance)
    {
        // El primer intento la alcanzaba y se deshizo; antes del segundo la cambian. En los dos casos la comprobación da un
        // motivo: si con lo cargado aún la alcanza, no se crea nada; si no, la Visita nace sin sugerencia. Lo que el primero dejó
        // en memoria (el destino del paquete) no puede sobrevivirle: enviaría la documentación a una Conversación ya ajena.
        var (conversacion, mensajeId, sugerencia) = SembrarSugerencia();
        Guid? mensajeDelPrimerIntento = null;
        var comprobacionesDelPrimero = 0;
        _serializacion.AntesDeReintentarTrasConfirmar = () =>
        {
            mensajeDelPrimerIntento = _gestiones.Gestiones.Should().ContainSingle().Subject.MensajeOrigenId;
            comprobacionesDelPrimero = _vecesComprobadoElDestino;
            if (fueraDeAlcance)
                conversacion.AsignarCliente(Guid.NewGuid());
            _motivoParaNoUsarDestino = () => "ya no es el destino autorizado";
            DeshacerLaResolucion();
            _visitas.Visitas.Clear();
            _visitaTrabajadores.Agregadas.Clear();
            _gestiones.Gestiones.Clear();
        };

        var resultado = await Handler().Handle(
            Crear([_asignada.Id]) with { SugerenciaVisitaCorreoId = sugerencia.Id }, CancellationToken.None);

        mensajeDelPrimerIntento.Should().Be(mensajeId, "control: el primer intento sí tenía la sugerencia");
        comprobacionesDelPrimero.Should().Be(1);
        _vecesComprobadoElDestino.Should().Be(2, "también sin alcanzarla se comprueba: es lo que deja cargado lo guardado");
        _sugerencias.Sugerencias.Should().ContainSingle().Which.Resuelta.Should().BeFalse("sigue pendiente para quien lleve ahora la Conversación");
        _destinosDelPaquete.Should().BeEmpty();
        _publicador.Publicados.Should().BeEmpty();
        if (!fueraDeAlcance)
        {
            resultado.EsFallido.Should().BeTrue();
            resultado.Error.Codigo.Should().Be("Visita.ConversacionCambiada");
            _unitOfWork.VecesGuardado.Should().Be(1, "control: el segundo intento no guardó nada");
            _visitas.Visitas.Should().BeEmpty();
            _visitaTrabajadores.Agregadas.Should().BeEmpty();
            _gestiones.Gestiones.Should().BeEmpty();
            return;
        }

        resultado.EsExitoso.Should().BeTrue(resultado.EsFallido ? resultado.Error.Codigo : "");
        _unitOfWork.VecesGuardado.Should().Be(2, "control: el segundo intento volvió a escribir");
        var visita = _visitas.Visitas.Should().ContainSingle().Subject;
        visita.Id.Should().Be(resultado.Valor);
        visita.Origen.Should().Be(OrigenVisita.Manual);
        visita.ConversacionOrigenId.Should().BeNull();
        _gestiones.Gestiones.Should().ContainSingle().Which.MensajeOrigenId.Should().BeNull();
    }

    [Fact]
    public async Task Los_tres_fallos_posteriores_al_alta_se_registran_con_el_id_de_visita()
    {
        var (_, _, sugerencia) = SembrarSugerencia();
        var registro = new RegistroQueCapturaTodo<CrearVisitaCommandHandler>();

        var resultado = await Handler(registro: registro, fallarDespuesDeGuardar: true).Handle(
            Crear([_asignada.Id, _sinAsignar.Id]) with { SugerenciaVisitaCorreoId = sugerencia.Id }, CancellationToken.None);

        resultado.EsExitoso.Should().BeTrue();
        _visitas.Visitas.Should().ContainSingle().Which.Id.Should().Be(resultado.Valor);
        foreach (var texto in new[]
        {
            "No se pudo evaluar el expediente documental de la visita {VisitaId}.",
            "No se pudo generar el paquete documental automático para la visita {VisitaId}.",
            "No se pudo registrar el evento de timeline para la visita {VisitaId}.",
        })
            RegistroM9Visitas.Comprobar(registro, texto, "VisitaId", resultado.Valor, nameof(InvalidOperationException));
    }

    [Fact]
    public async Task Si_falla_la_propia_comprobacion_posterior_al_guardado_la_Visita_queda_creada_y_no_se_publica_el_evento()
    {
        var (_, _, sugerencia) = SembrarSugerencia();
        var registro = new RegistroQueCapturaTodo<CrearVisitaCommandHandler>();
        _motivoParaNoUsarDestino = () => _unitOfWork.VecesGuardado == 0 ? null : throw new InvalidOperationException(RegistroM9Visitas.Correo);

        var resultado = await Handler(registro: registro).Handle(
            Crear([_asignada.Id]) with { SugerenciaVisitaCorreoId = sugerencia.Id }, CancellationToken.None);

        resultado.EsExitoso.Should().BeTrue(resultado.EsFallido ? resultado.Error.Codigo : "");
        _visitas.Visitas.Should().ContainSingle().Which.Id.Should().Be(resultado.Valor);
        sugerencia.Resuelta.Should().BeTrue("control: antes de guardar la comprobación sí respondió");
        _publicador.Publicados.Should().BeEmpty("sin poder comprobar la Conversación no se escribe en ella");
        RegistroM9Visitas.Comprobar(
            registro, "No se pudo registrar el evento de timeline para la visita {VisitaId}.", "VisitaId", resultado.Valor, nameof(InvalidOperationException));
    }

    /// <summary>Lo que hace la base al deshacer un intento: la sugerencia que resolvió vuelve a estar pendiente.</summary>
    private void DeshacerLaResolucion()
    {
        var resuelta = _sugerencias.Sugerencias.Should().ContainSingle().Subject;
        resuelta.Resuelta.Should().BeTrue("control: el intento que se deshace la había resuelto");
        var pendiente = new SugerenciaVisitaCorreo(resuelta.MensajeId, resuelta.CentroId, Inicio, Fin, "Pide visita", 90, 90, 90);
        typeof(Entity).GetProperty(nameof(Entity.Id))!.SetValue(pendiente, resuelta.Id);
        _sugerencias.Sugerencias.Clear();
        _sugerencias.Agregar(pendiente);
        _comunicaciones.ListaSugerenciasVisitaCorreo.Clear();
        _comunicaciones.ListaSugerenciasVisitaCorreo.Add(pendiente);
    }

    private (Conversacion Conversacion, Guid MensajeId, SugerenciaVisitaCorreo Sugerencia) SembrarSugerencia(Guid? clienteEmpresarialId = null)
    {
        var conversacion = new Conversacion("Pide visita el lunes", clienteId: clienteEmpresarialId ?? _clienteDeMiCartera);
        var mensaje = conversacion.AgregarMensaje(DireccionMensaje.Entrante, CanalConversacion.Correo, "obra@contraparte.es", "<p>El lunes.</p>");
        _comunicaciones.ListaConversaciones.Add(conversacion);
        _guardadas.Agregar(conversacion);
        _comunicaciones.ListaMensajes.Add(mensaje);
        var sugerencia = new SugerenciaVisitaCorreo(mensaje.Id, _centro.Id, Inicio, Fin, "Pide visita", 90, 90, 90);
        _comunicaciones.ListaSugerenciasVisitaCorreo.Add(sugerencia);
        _sugerencias.Agregar(sugerencia);
        return (conversacion, mensaje.Id, sugerencia);
    }

    /// <summary>La conversación es de otro Cliente empresarial que quien crea la Visita también alcanza: las Gestiones tampoco la citan.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Con_el_Centro_de_otro_Cliente_empresarial_nada_de_lo_creado_apunta_a_la_conversacion(bool aceptado)
    {
        var (_, _, sugerencia) = SembrarSugerencia(Guid.NewGuid());

        var resultado = await Handler(alcance: new AlcanceDatosServiceFalso(tieneAccesoTotal: true))
            .Handle(Crear([_asignada.Id, _sinAsignar.Id]) with { SugerenciaVisitaCorreoId = sugerencia.Id, SinSuConversacion = aceptado }, CancellationToken.None);

        _destinosDelPaquete.Should().BeEmpty();
        if (!aceptado)
        {
            resultado.Error.Codigo.Should().Be(CrearVisitaCommandHandler.CodigoCentroDeOtroCliente);
            NadaCreado();
            return;
        }

        resultado.EsExitoso.Should().BeTrue(resultado.EsFallido ? resultado.Error.Codigo : "");
        _visitas.Visitas.Should().ContainSingle().Which.ConversacionOrigenId.Should().BeNull();
        _gestiones.Gestiones.Should().NotBeEmpty().And.OnlyContain(g => g.MensajeOrigenId == null);
        sugerencia.Resuelta.Should().BeTrue();
    }

    /// <summary>
    /// El primer intento se deshizo y, antes del segundo, otra persona creó la Visita de la misma sugerencia: tiene el mismo Id, pero no
    /// es la de esta petición, así que ni se da por creada ni se envía otro paquete.
    /// </summary>
    [Fact]
    public async Task En_un_reintento_la_Visita_que_creo_otra_persona_no_pasa_por_propia()
    {
        var (_, _, sugerencia) = SembrarSugerencia();
        var ajena = new Visita(_centro.Id, DiaDeNegocio.Hoy(), DiaDeNegocio.Hoy(), null, sugerenciaId: sugerencia.Id);
        _serializacion.AntesDeReintentarTrasConfirmar = () =>
        {
            _visitas.Visitas.Clear();
            _visitas.Visitas.Add(ajena);
        };

        var resultado = await Handler().Handle(
            Crear([_asignada.Id]) with { SugerenciaVisitaCorreoId = sugerencia.Id }, CancellationToken.None);

        resultado.Error.Codigo.Should().Be(CrearVisitaCommandHandler.CodigoYaCreadaDesdeLaSugerencia);
        _visitas.Visitas.Should().ContainSingle().Which.Should().BeSameAs(ajena);
        _destinosDelPaquete.Should().BeEmpty();
    }

    /// <summary>Se sabe antes de guardar, sin esperar a que choque la clave primaria, y antes de preguntar por el Centro de otro Cliente empresarial.</summary>
    [Fact]
    public async Task Con_la_Visita_ya_creada_se_dice_antes_que_ninguna_otra_cosa_y_no_se_guarda_nada()
    {
        var (_, _, sugerencia) = SembrarSugerencia(Guid.NewGuid());
        _visitas.Visitas.Add(new Visita(_centro.Id, DiaDeNegocio.Hoy(), DiaDeNegocio.Hoy(), null, sugerenciaId: sugerencia.Id));

        var resultado = await Handler(alcance: new AlcanceDatosServiceFalso(tieneAccesoTotal: true)).Handle(
            Crear([_asignada.Id]) with { SugerenciaVisitaCorreoId = sugerencia.Id }, CancellationToken.None);

        resultado.Error.Codigo.Should().Be(CrearVisitaCommandHandler.CodigoYaCreadaDesdeLaSugerencia);
        _visitas.Visitas.Should().ContainSingle();
        _unitOfWork.VecesGuardado.Should().Be(0);
    }

    /// <summary>Quien no alcanza la conversación no se entera de que la sugerencia ya tiene Visita: la suya nace sin ella, como siempre.</summary>
    [Fact]
    public async Task Fuera_del_alcance_de_la_conversacion_no_se_dice_que_ya_hay_una_Visita()
    {
        var (_, _, sugerencia) = SembrarSugerencia(Guid.NewGuid());
        _visitas.Visitas.Add(new Visita(_centro.Id, DiaDeNegocio.Hoy(), DiaDeNegocio.Hoy(), null, sugerenciaId: sugerencia.Id));
        var alcance = new AlcanceDatosServiceFalso(
            tieneAccesoTotal: false, clienteIdsVisibles: [_clienteDeMiCartera], centroIdsVisibles: [_centro.Id]);

        var resultado = await Handler(alcance: alcance).Handle(
            Crear([_asignada.Id]) with { SugerenciaVisitaCorreoId = sugerencia.Id }, CancellationToken.None);

        resultado.EsExitoso.Should().BeTrue(resultado.EsFallido ? resultado.Error.Codigo : "");
        resultado.Valor.Should().NotBe(sugerencia.Id);
        _visitas.Visitas.Should().HaveCount(2);
    }

    [Fact]
    public async Task Sin_el_servicio_de_alta_una_peticion_que_asigna_falla_cerrada()
    {
        var resultado = await Handler(sinServicioDeAlta: true).Handle(Crear([_sinAsignar.Id]), CancellationToken.None);

        resultado.Error.Codigo.Should().Be(AltaDeVisitaConAsignaciones.CodigoSinAutoridad);
        NadaCreado();
    }

    [Fact]
    public void Con_AsignarYCrearGestiones_el_validador_aplica_el_tope_del_alta_de_Asignaciones_en_lote()
    {
        var validador = new CrearVisitaCommandValidator();
        var tope = CrearAsignacionesCommandValidator.MaximoTrabajadoresPorLote;
        var demasiados = Enumerable.Range(0, tope + 1).Select(_ => Guid.NewGuid()).ToList();
        var justos = demasiados.Take(tope).ToList();

        validador.Validate(Crear(demasiados)).IsValid.Should().BeFalse();
        validador.Validate(Crear(justos)).IsValid.Should().BeTrue();
        validador.Validate(Crear([.. justos, justos[0]])).IsValid.Should().BeTrue("cuenta los Trabajadores distintos");
        validador.Validate(Crear(demasiados, asignar: false)).IsValid.Should().BeTrue("sin asignar, la Visita no da de alta Asignaciones");
    }

    // ---- Vista previa: las mismas comprobaciones, sin escribir nada

    private ObtenerPlanAltaVisitaQueryHandler Vista(IAlcanceDatosService alcance, IAutoridadAsignacionesService? autoridad = null) =>
        new(_centros, _trabajadores, _empresas, alcance, autoridad ?? new AutoridadFalsa(), Plan());

    [Fact]
    public async Task La_vista_previa_ensena_el_mismo_plan_que_ejecuta_el_Command()
    {
        var previa = await Vista(AlcanceDeMiCartera())
            .Handle(new ObtenerPlanAltaVisitaQuery(_centro.Id, Fin, [_asignada.Id, _sinAsignar.Id]), CancellationToken.None);

        previa.Should().NotBeNull();
        previa!.PuedeAsignar.Should().BeTrue();
        previa.Plan.Asignaciones.Select(a => a.TrabajadorId).Should().Equal(_sinAsignar.Id);
        previa.Plan.Gestiones.Should().HaveCount(2);
        _gestiones.Gestiones.Should().BeEmpty();
        _asignaciones.Asignaciones.Should().ContainSingle();
    }

    [Fact]
    public async Task La_vista_previa_fuera_de_cartera_o_con_un_Trabajador_ajeno_no_devuelve_nada()
    {
        var fueraDeCartera = new AlcanceDatosServiceFalso(tieneAccesoTotal: false, clienteIdsVisibles: [Guid.NewGuid()]);

        (await Vista(fueraDeCartera).Handle(new ObtenerPlanAltaVisitaQuery(_centro.Id, Fin, [_sinAsignar.Id]), CancellationToken.None))
            .Should().BeNull();
        (await Vista(AlcanceDeMiCartera()).Handle(new ObtenerPlanAltaVisitaQuery(_centro.Id, Fin, [_deOtraEmpresa.Id]), CancellationToken.None))
            .Should().BeNull();
    }

    [Fact]
    public async Task La_vista_previa_por_encima_del_tope_del_Command_no_devuelve_plan()
    {
        // Mismo tope que CrearVisitaCommandValidator con AsignarYCrearGestiones: el Command rechazaría la Visita.
        var demasiados = Enumerable.Range(0, CrearAsignacionesCommandValidator.MaximoTrabajadoresPorLote).Select(_ => Guid.NewGuid())
            .Append(_sinAsignar.Id).ToList();

        (await Vista(AlcanceDeMiCartera()).Handle(new ObtenerPlanAltaVisitaQuery(_centro.Id, Fin, demasiados), CancellationToken.None))
            .Should().BeNull();
    }

    [Fact]
    public async Task La_vista_previa_avisa_cuando_falta_autoridad_para_asignar()
    {
        var previa = await Vista(AlcanceDeMiCartera(), new AutoridadFalsa { SobreTrabajador = false })
            .Handle(new ObtenerPlanAltaVisitaQuery(_centro.Id, Fin, [_sinAsignar.Id]), CancellationToken.None);

        previa!.PuedeAsignar.Should().BeFalse();
    }

    [Fact]
    public async Task La_vista_previa_ensena_quien_solapa_y_no_lo_ofrece_asignar()
    {
        var cerrada = new Asignacion(_sinAsignar.Id, _centro.Id, DiaDeNegocio.Hoy().AddDays(-5));
        cerrada.DarDeBaja(DiaDeNegocio.Hoy().AddDays(1));
        _asignaciones.Agregar(cerrada);

        var previa = await Vista(AlcanceDeMiCartera())
            .Handle(new ObtenerPlanAltaVisitaQuery(_centro.Id, Fin, [_asignada.Id, _sinAsignar.Id]), CancellationToken.None);

        previa!.Plan.Asignaciones.Should().BeEmpty();
        previa.Plan.Solapadas.Select(s => s.TrabajadorId).Should().Equal(_sinAsignar.Id);
    }

    // ---- Falsos

    /// <summary>
    /// Asigna a quien no tiene Asignación activa, separa a quien solapa (DEC-19, salvo con <paramref name="sinSolapadas"/>) y pide
    /// un único Tipo a todos: la regla en sí la prueban ReglaGestionesDeVisitaTests y PlanAltaVisitaServiceTests.
    /// </summary>
    private sealed class PlanFalso(AsignacionRepositorioFalso asignaciones, List<Trabajador> trabajadores, Guid tipoId, bool sinSolapadas)
        : IPlanAltaVisitaService
    {
        public Task<PlanAltaVisitaDto> CalcularAsync(
            Guid centroId, DateOnly fechaFin, DateOnly hoy, IReadOnlyCollection<Guid> trabajadorIds, CancellationToken cancellationToken)
        {
            var deLaVisita = trabajadores.Where(t => trabajadorIds.Contains(t.Id)).ToList();
            var situacion = deLaVisita.ToDictionary(t => t.Id, t => ReglaGestionesDeVisita.SituacionAsignacion(
                asignaciones.Asignaciones.Where(a => a.TrabajadorId == t.Id && a.CentroId == centroId)
                    .Select(a => new AsignacionEnPlan(a.FechaAlta, a.FechaBaja)),
                hoy));
            bool Solapa(Trabajador t) => !sinSolapadas && situacion[t.Id].Solapa;
            string NombreCompleto(Trabajador t) => t.Nombre + " " + t.Apellidos;

            return Task.FromResult(new PlanAltaVisitaDto(
                deLaVisita
                    .Where(t => !situacion[t.Id].Asignado && !Solapa(t))
                    .Select(t => new AsignacionPrevistaDto(t.Id, NombreCompleto(t)))
                    .ToList(),
                deLaVisita.Select(t => new GestionPrevistaDto(t.Id, NombreCompleto(t), tipoId, "Formación PRL", MotivoGestionPrevista.Falta)).ToList(),
                deLaVisita
                    .Where(t => !situacion[t.Id].Asignado && Solapa(t))
                    .Select(t => new AsignacionPrevistaDto(t.Id, NombreCompleto(t)))
                    .ToList()));
        }
    }

    private sealed class AutoridadFalsa : IAutoridadAsignacionesService
    {
        public bool SobreCentro { get; set; } = true;
        public bool SobreTrabajador { get; set; } = true;

        public Task<bool> PuedeModificarAsignacionesDelCentroAsync(Guid centroId, CancellationToken cancellationToken = default) =>
            Task.FromResult(SobreCentro);

        public Task<IReadOnlyList<Guid>> FiltrarCentrosConAutoridadAsync(
            IReadOnlyList<Guid> centroIds, CancellationToken cancellationToken = default) =>
            Task.FromResult(SobreCentro ? centroIds : (IReadOnlyList<Guid>)[]);

        public Task<IReadOnlyList<Guid>> FiltrarTrabajadoresConAutoridadAsync(
            IReadOnlyList<Guid> trabajadorIds, CancellationToken cancellationToken = default) =>
            Task.FromResult(SobreTrabajador ? trabajadorIds : (IReadOnlyList<Guid>)[]);
    }

    private sealed class InvalidadorQueNoHaceNada : IInvalidadorAlcance
    {
        public void Invalidar() { }
    }

    private sealed class PaqueteQueNoEnvia(
        List<DestinoPaqueteVisita> destinos, Func<string?> motivoParaNoUsarDestino, bool fallar) : IPaqueteDocumentalVisitaService
    {
        public Task<string?> MotivoParaNoUsarDestinoAsync(DestinoPaqueteVisita destino, CancellationToken cancellationToken = default) =>
            Task.FromResult(motivoParaNoUsarDestino());

        public Task GenerarYEnviarAsync(Guid visitaId, DestinoPaqueteVisita destino, CancellationToken cancellationToken = default)
        {
            destinos.Add(destino);
            return fallar ? throw new InvalidOperationException(RegistroM9Visitas.Correo) : Task.CompletedTask;
        }

        public Task<PaqueteDocumentalZip?> ConstruirAsync(Guid visitaId, bool conIndiceDeNoIncluidos = false,
            Func<CaeManager.Application.Documentos.PaqueteDocumental.RevisionFirmas, Task<bool>>? confirmarFirmasAsync = null, CancellationToken cancellationToken = default) =>
            Task.FromResult<PaqueteDocumentalZip?>(null);

        public Task<LoQueNoViaja> LoQueNoViajaraAsync(Guid visitaId, CancellationToken cancellationToken = default) =>
            Task.FromResult(new LoQueNoViaja([], [], [], []));
    }

    private sealed class PublicadorQueFalla : IPublisher
    {
        public Task Publish(object notification, CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException(RegistroM9Visitas.Correo);

        public Task Publish<TNotification>(TNotification notification, CancellationToken cancellationToken = default)
            where TNotification : INotification => throw new InvalidOperationException(RegistroM9Visitas.Correo);
    }

    private sealed class EvaluadorQueNoSella : IEvaluadorExpedienteVisitaService
    {
        public Task<bool> EvaluarAsync(Guid visitaId, CancellationToken cancellationToken = default) => Task.FromResult(false);

        public Task EvaluarPorDocumentoAsync(Guid documentoId, CancellationToken cancellationToken = default) => Task.CompletedTask;
    }

    private sealed class VisitaTrabajadoresFalsos : IVisitaTrabajadorRepository
    {
        public List<VisitaTrabajador> Agregadas { get; } = [];

        public Task<IReadOnlyList<VisitaTrabajador>> ObtenerPorVisitaAsync(Guid visitaId, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<VisitaTrabajador>>([]);

        public void Agregar(VisitaTrabajador visitaTrabajador) => Agregadas.Add(visitaTrabajador);

        public void Eliminar(VisitaTrabajador visitaTrabajador) { }
    }
}
