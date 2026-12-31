using CaeManager.Application.Common;
using CaeManager.Application.Inbound.Autorizacion;
using CaeManager.Application.Inbound.ContratosAcceso;
using CaeManager.Application.Inbound.ContratosAcceso.Commands.ActualizarContratoAcceso;
using CaeManager.Application.Inbound.ContratosAcceso.Commands.CancelarContratoAcceso;
using CaeManager.Application.Inbound.ContratosAcceso.Commands.CambiarSuspensionContratoAcceso;
using CaeManager.Application.Inbound.ContratosAcceso.Commands.CerrarContratoAcceso;
using CaeManager.Application.Inbound.ContratosAcceso.Commands.CrearContratoAcceso;
using CaeManager.Application.Inbound.ContratosAcceso.Commands.EliminarContratoAcceso;
using CaeManager.Application.Inbound.ContratosAcceso.Commands.FijarCondicionesContratoAcceso;
using CaeManager.Application.Inbound.ContratosAcceso.Commands.RenovarContratoAcceso;
using CaeManager.Application.Inbound.ContratosAcceso.EvidenciasInbound;
using CaeManager.Application.Inbound.ContratosAcceso.Eventos;
using CaeManager.Application.Inbound.ContratosAcceso.Queries;
using CaeManager.Application.Inbound.ContratosAcceso.Queries.ObtenerContratoAccesoPorId;
using CaeManager.Application.Inbound.ContratosAcceso.Queries.ObtenerContratosAcceso;
using CaeManager.Application.Tests.BandejaSalida;
using CaeManager.Application.Tests.Clientes;
using CaeManager.Application.Tests.Documentos;
using CaeManager.Application.Tests.Integraciones;
using CaeManager.Application.Tests.Plantillas;
using CaeManager.Domain.Auditoria;
using CaeManager.Domain.Centros;
using CaeManager.Domain.Common;
using CaeManager.Domain.Inbound.CatalogoBase;
using CaeManager.Domain.Inbound.ContratosAcceso;
using CaeManager.Domain.Inbound.EvidenciasInbound;
using CaeManager.Domain.Empresas;
using FluentAssertions;
using Xunit;

namespace CaeManager.Application.Tests.Inbound.ContratosAcceso;

internal sealed class SinRiesgosDeOrigen : Application.Inbound.ContratosAcceso.Riesgos.IRiesgosContrato
{
    public void Agregar(RiesgoContrato riesgo) => throw new NotSupportedException();
    public Task<RiesgoContrato?> ReleerAsync(Guid contratoId, Guid id, CancellationToken ct) => throw new NotSupportedException();
}

/// <summary>
/// Autoridad del contrato de acceso: la del Cliente empresarial titular del Centro, como en Proyecto
/// (ver ProyectoAutorizacionEscrituraTests). Cada escritura fuera de alcance falla con «no encontrado» y no guarda
/// nada; cada lectura fuera de alcance responde como si el contrato no existiera.
/// </summary>
public class ContratoAccesoAutorizacionTests
{
    private readonly VigenciasSuspensionFalsas _vigencias = new();
    private static readonly DateOnly Inicio = new(2026, 3, 1);
    private const string ContactoNombre = "Javier Lacasa Pérez";
    private const string ContactoCorreo = "administracion@contratista.example";

    private readonly Empresa _cliente = new("Cliente empresarial titular", "B10380186");
    private readonly Empresa _otroCliente = new("Otro Cliente empresarial", "B10380202");
    // Una Empresa contraparte sin Relación Empresarial, como las que da de alta Inbound: la elige cualquier alcance (B-06).
    private readonly Empresa _contratista = Empresa.CrearComoContraparte("Empresa contratista", "B10380194");
    private readonly Guid _tenant = Guid.NewGuid();
    private readonly ContratoAccesoRepositorioFalso _repositorio = new();
    private readonly CentrosQueryContextFalso _centros = new();
    private readonly EmpresasQueryContextFalso _empresas = new();
    private readonly UnitOfWorkFalso _unitOfWork = new();
    private readonly Centro _centro;
    private readonly Centro _centroDeOtroCliente;

    public ContratoAccesoAutorizacionTests()
    {
        _centro = new Centro(_cliente.Id, _cliente.Id, "Centro de trabajo del titular");
        _centroDeOtroCliente = new Centro(_otroCliente.Id, _otroCliente.Id, "Centro de trabajo de otro Cliente empresarial");
        _centros.ListaCentros.AddRange([_centro, _centroDeOtroCliente]);
        _empresas.ListaEmpresas.AddRange([_cliente, _otroCliente, _contratista]);
        foreach (var empresa in _empresas.ListaEmpresas)
            TenantDeEntidad.Fijar(empresa, _tenant);
    }

    /// <summary>Como el servicio real: los Centros visibles son los de los Clientes empresariales visibles.</summary>
    private AlcanceDatosServiceFalso AlcanceSinAcceso(Guid? clienteVisible = null) =>
        new(tieneAccesoTotal: false, clienteIdsVisibles: clienteVisible is { } id ? [id] : [],
            centroIdsVisibles: _centros.ListaCentros.Where(c => c.ClienteId == clienteVisible).Select(c => c.Id).ToList());

    private readonly Guid _usuario = Guid.NewGuid();
    private readonly List<EvidenciaInbound> _evidencias = [];
    private readonly HashSet<Guid> _centrosDeBaja = [];

    /// <summary>Hoy es dos días antes del inicio del contrato: Cancelar todavía cabe.</summary>
    private static readonly TimeProvider AntesDelInicio = new RelojFijo(new DateTimeOffset(2026, 2, 27, 9, 0, 0, TimeSpan.Zero));

    /// <summary>Hoy es cinco días después del inicio del contrato: ya empezó, y un Suspendido se puede finalizar.</summary>
    private static readonly TimeProvider DespuesDelInicio = new RelojFijo(new DateTimeOffset(2026, 3, 6, 9, 0, 0, TimeSpan.Zero));

    private CerrarContratoAccesoCommandHandler Cerrar(TimeProvider reloj, BandejaSalidaFalsa bandeja,
        AlcanceDatosServiceFalso? cartera = null) =>
        new(_repositorio, cartera ?? new(false, [_cliente.Id], centroIdsVisibles: [_centro.Id]), _unitOfWork,
            new AutorizacionInboundQuePermite(), bandeja, reloj, new TransaccionDeComandoFalsa(), new InvalidadorAlcanceInerte(), ConsultasDeEdicion());

    private ActualizarContratoAccesoCommandHandler Actualizar(AlcanceDatosServiceFalso alcance, bool notasVisibles = true) =>
        new(_repositorio, alcance, _unitOfWork, new CurrentUserServiceFalso(_usuario), AntesDelInicio, new AutorizacionInboundQuePermite(),
            new PoliticaNotaInternaFalsa(notasVisibles), new TransaccionDeComandoFalsa(), new InvalidadorAlcanceInerte(),
            ConsultasDeEdicion(), new Configuracion.TenantActualFijo(_tenant));

    private ContratosAccesoQueryContextFalso ConsultasDeEdicion()
    {
        var consultas = new ContratosAccesoQueryContextFalso();
        consultas.ListaContratos.AddRange(_repositorio.Contratos);
        consultas.CentrosDeBaja.UnionWith(_centrosDeBaja);
        return consultas;
    }

    private RenovarContratoAccesoCommandHandler Renovar(AlcanceDatosServiceFalso alcance, TimeProvider? reloj = null,
        IInvalidadorAlcance? invalidador = null)
    {
        var consultas = new ContratosAccesoQueryContextFalso();
        consultas.ListaContratos.AddRange(_repositorio.Contratos);
        return new(_repositorio, alcance, _unitOfWork, new CurrentUserServiceFalso(_usuario), reloj ?? AntesDelInicio,
            new AutorizacionInboundQuePermite(), consultas, new Configuracion.TenantActualFijo(_tenant),
            new TransaccionDeComandoFalsa(), invalidador ?? new InvalidadorAlcanceInerte());
    }

    private AlcanceDatosServiceFalso CarteraDeRenovacion() =>
        new(tieneAccesoTotal: false, clienteIdsVisibles: [_cliente.Id], centroIdsVisibles: [_centro.Id]);

    private CancelarContratoAccesoCommandHandler Cancelar(AlcanceDatosServiceFalso alcance, TimeProvider? reloj = null) =>
        new(_repositorio, new EvidenciasFalsas(_evidencias), alcance, _unitOfWork, reloj ?? AntesDelInicio, new AutorizacionInboundQuePermite());

    private EliminarContratoAccesoCommandHandler Eliminar(AlcanceDatosServiceFalso alcance, TimeProvider? reloj = null) =>
        new(_repositorio, alcance, _unitOfWork, new CurrentUserServiceFalso(_usuario), reloj ?? AntesDelInicio, new AutorizacionInboundQuePermite());

    private FijarCondicionesContratoAccesoCommandHandler FijarCondiciones(AlcanceDatosServiceFalso alcance) =>
        new(_repositorio, alcance, _unitOfWork, new AutorizacionInboundQuePermite(), new TransaccionDeComandoFalsa(),
            new InvalidadorAlcanceInerte(), ConsultasDeEdicion(), new Configuracion.TenantActualFijo(_tenant),
            new CurrentUserServiceFalso(_usuario), TimeProvider.System);

    private static readonly CondicionesContratoAccesoDatos ConCupo =
        new(TipoContratoAcceso.Temporal, PropiaActividadContrato.No, 1, 8, 2, "Aforo del muelle");

    private readonly Requisitos.CatalogoBaseQueryContextFalso _catalogoAlta = new();
    private readonly RetirarConFechaCommandsTests.ActividadesFalsas _actividadesAlta = new();

    private CrearContratoAccesoCommandHandler Crear(AlcanceDatosServiceFalso alcance, TransaccionDeComandoFalsa? transaccion = null) =>
        new(_repositorio, _centros, _empresas, new ContratosAccesoQueryContextFalso(), alcance, new CurrentUserServiceFalso(_usuario),
            new Configuracion.TenantActualFijo(_tenant), _unitOfWork, new AutorizacionInboundQuePermite(),
            transaccion ?? new TransaccionDeComandoFalsa(), _catalogoAlta, _actividadesAlta, AntesDelInicio,
            new SinRiesgosDeOrigen(), new ActorAuditoriaFijoFalso(), new Common.AlcanceMemoizadoFalso(alcance), requisitos: null!);

    private ContratoAcceso ContratoExistente(Guid? clienteEmpresarialId = null)
    {
        var contrato = ContratoAcceso.Crear(clienteEmpresarialId ?? _cliente.Id, _centro.Id, _contratista.Id, Inicio, null, "Nota");
        TenantDeEntidad.Fijar(contrato, _tenant);
        _repositorio.Agregar(contrato);
        return contrato;
    }

    // ── Alta ─────────────────────────────────────────────────────────────────────────

    [Fact]
    public void La_ficha_del_Tenant_TCE_distingue_las_ramas_y_conserva_el_nivel_de_las_retiradas()
    {
        var contrato = ContratoExistente();
        var raiz = contrato.Participaciones.Single();
        var otra = contrato.AnadirParticipacion(Guid.NewGuid(), Inicio);
        var hija = contrato.AnadirParticipacion(Guid.NewGuid(), Inicio, participacionPadreId: raiz.Id);
        var nieta = contrato.AnadirParticipacion(Guid.NewGuid(), Inicio, participacionPadreId: hija.Id);
        contrato.RetirarParticipacionPorId(nieta.Id, Inicio, Guid.NewGuid(), DateTime.SpecifyKind(
            Inicio.AddDays(1).ToDateTime(TimeOnly.MinValue), DateTimeKind.Utc));
        var filas = ContratoAccesoDto.Desde(contrato, Inicio, false).Participaciones.ToDictionary(p => p.Id);
        filas[raiz.Id].NivelSubcontratacion.Should().Be(0);
        filas[otra.Id].ParticipacionPadreId.Should().BeNull();
        filas[hija.Id].ParticipacionPadreId.Should().Be(raiz.Id);
        filas[hija.Id].NivelSubcontratacion.Should().Be(1);
        filas[nieta.Id].ParticipacionPadreId.Should().Be(hija.Id);
        filas[nieta.Id].NivelSubcontratacion.Should().Be(2);
        filas[nieta.Id].Estado.Should().Be(EstadoParticipacionContrato.Retirada);
        ContratoAccesoDto.Desde(contrato, Inicio, false, incluirParticipaciones: false).Participaciones.Should().BeEmpty();
    }

    [Fact]
    public async Task Preparar_desde_otra_ficha_solo_reutiliza_el_Centro_y_las_condiciones_estructuradas()
    {
        var anterior = ContratoAcceso.Crear(_cliente.Id, _centro.Id, Guid.NewGuid(), Inicio, null,
            "Nota reservada", ConCupo.ADominio().Valor);
        anterior.EstablecerContacto("Contacto anterior", "anterior@example.org");
        var ficha = ContratoAccesoDto.Desde(anterior, Inicio, conNotaInterna: true);
        var inicio = Inicio.AddMonths(1);
        var alta = CrearContratoAccesoCommand.DesdeFicha(ficha, _contratista.Id, inicio, inicio.AddMonths(3),
            ContactoNombre, ContactoCorreo);

        alta.Notas.Should().BeNull();
        alta.Condiciones.Should().Be(ConCupo with { MotivoCupo = null });
        new CrearContratoAccesoCommandValidator().Validate(alta).IsValid.Should().BeFalse();
        var revisada = alta with { Condiciones = alta.Condiciones! with { MotivoCupo = "Aforo revisado" } };
        new CrearContratoAccesoCommandValidator().Validate(revisada).IsValid.Should().BeTrue();
        var resultado = await Crear(AlcanceSinAcceso(_cliente.Id)).Handle(revisada, default);

        resultado.EsExitoso.Should().BeTrue();
        var nuevo = _repositorio.Contratos.Should().ContainSingle().Which;
        nuevo.Id.Should().NotBe(ficha.Id);
        nuevo.CentroId.Should().Be(ficha.CentroId);
        nuevo.FechaInicio.Should().Be(inicio);
        nuevo.ContactoNombre.Should().Be(ContactoNombre);
        nuevo.ContactoCorreo.Should().Be(ContactoCorreo);
        nuevo.Participaciones.Should().ContainSingle(p => p.EmpresaContratistaId == _contratista.Id);
    }

    [Fact]
    public async Task Copiar_actividades_selecciona_el_dia_de_origen_y_la_previa_usa_solo_la_seleccion_revisada()
    {
        var anterior = ContratoAcceso.Crear(_cliente.Id, _centro.Id, Guid.NewGuid(), Inicio, null, null);
        var ficha = ContratoAccesoDto.Desde(anterior, Inicio, conNotaInterna: false);
        var baseAlta = CrearContratoAccesoCommand.DesdeFicha(ficha, _contratista.Id, Inicio, null,
            ContactoNombre, ContactoCorreo);
        var sinDatos = () => baseAlta.ConActividadesDe(ficha with { Actividades = null }, Inicio);
        sinDatos.Should().Throw<InvalidOperationException>();
        var vigente = new ActividadCatalogo("montaje", "Montaje");
        _catalogoAlta.Actividades.Add(vigente);
        var segunda = Guid.NewGuid();
        var actividad = new ActividadContratoDto(Guid.NewGuid(), vigente.Id, Inicio, Inicio, false, Guid.NewGuid());
        var copia = baseAlta.ConActividadesDe(ficha with
        {
            Actividades =
            [
                actividad, actividad with { ActividadId = segunda },
                actividad with { ActividadId = Guid.NewGuid(), Anulada = true },
                actividad with { ActividadId = Guid.NewGuid(), PrimerDia = Inicio.AddDays(1), UltimoDia = null },
                actividad with { ActividadId = Guid.NewGuid(), PrimerDia = Inicio.AddDays(-2), UltimoDia = Inicio.AddDays(-1) }
            ]
        }, Inicio);
        var fuera = () => baseAlta.ConActividadesDe(ficha with { Actividades = [actividad], FechaCierreReal = Inicio }, Inicio.AddDays(1));
        fuera.Should().Throw<ArgumentOutOfRangeException>();
        var cancelado = () => baseAlta.ConActividadesDe(ficha with
        {
            Actividades = [actividad],
            Estado = EstadoContratoAcceso.Cancelado
        }, Inicio);
        cancelado.Should().Throw<InvalidOperationException>();
        copia.ActividadIds.Should().BeEquivalentTo([vigente.Id, segunda]);
        var revisada = copia with { ActividadIds = [vigente.Id] };
        var previa = revisada.PrepararConsultaDeRequisitos("ES");
        previa.ContratoAccesoId.Should().BeNull();
        previa.CentroId.Should().Be(_centro.Id);
        previa.ActividadIds.Should().Equal(vigente.Id);
        previa.RiesgoIds.Should().BeNull();

        var resultado = await Crear(AlcanceSinAcceso(_cliente.Id)).Handle(revisada, default);
        resultado.EsExitoso.Should().BeTrue();
        var nueva = _actividadesAlta.Lista.Should().ContainSingle().Which;
        nueva.Id.Should().NotBe(actividad.Id);
        nueva.ContratoAccesoId.Should().Be(resultado.Valor);
        nueva.ActividadId.Should().Be(vigente.Id);
        nueva.AnadidaPorUsuarioId.Should().Be(_usuario);
        nueva.VigenteHasta.Should().BeNull();
        _unitOfWork.VecesGuardado.Should().Be(1);
    }

    [Fact]
    public async Task Una_actividad_retirada_o_duplicada_impide_el_alta_completa()
    {
        var a = new ActividadCatalogo("montaje", "Montaje");
        var b = new ActividadCatalogo("visita", "Visita");
        b.Retirar();
        _catalogoAlta.Actividades.AddRange([a, b]);
        var solicitud = new CrearContratoAccesoCommand(_cliente.Id, _centro.Id, _contratista.Id, Inicio, null, null,
            ContactoNombre: ContactoNombre, ContactoCorreo: ContactoCorreo)
        { ActividadIds = [a.Id, b.Id] };
        var crear = Crear(AlcanceSinAcceso(_cliente.Id));
        (await crear.Handle(solicitud, default)).Error.Codigo.Should().Be("ActividadContrato.ActividadNoEncontrada");
        var duplicada = solicitud with { ActividadIds = [a.Id, a.Id] };
        new CrearContratoAccesoCommandValidator().Validate(duplicada).IsValid.Should().BeFalse();
        (await crear.Handle(duplicada, default)).EsFallido.Should().BeTrue();
        _actividadesAlta.Lista.Should().BeEmpty();
        _repositorio.Contratos.Should().BeEmpty();
        _unitOfWork.VecesGuardado.Should().Be(0);
    }

    private CrearContratosAccesoCommand AltaAgrupada(params Guid[] ids) =>
        new(new CrearContratoAccesoCommand(_cliente.Id, ids[0], _contratista.Id, Inicio, Inicio.AddMonths(3), "Turno de mañana",
            new(TipoContratoAcceso.Recurrente, PropiaActividadContrato.Si, 2, 10, 4, "Aforo"),
            ContactoNombre, ContactoCorreo), ids[1..]);

    private CrearContratosAccesoCommandHandler CrearAgrupada(TransaccionDeComandoFalsa transaccion, AlcanceDatosServiceFalso? cartera = null) =>
        new(Crear(cartera ?? AlcanceSinAcceso(_cliente.Id), transaccion), transaccion, new AutorizacionInboundQuePermite());

    [Fact]
    public async Task El_alta_agrupada_conserva_los_datos_y_guarda_en_orden_de_Centro_en_una_transaccion()
    {
        var sur = new Centro(_cliente.Id, _cliente.Id, "Planta sur");
        _centros.ListaCentros.Add(sur);
        var ids = new[] { _centro.Id, sur.Id }.OrderDescending().ToArray();
        var alta = AltaAgrupada(ids);
        var transaccion = new TransaccionDeComandoFalsa();

        var resultado = await CrearAgrupada(transaccion).Handle(alta, CancellationToken.None);

        resultado.Valor.Should().Be(2);
        transaccion.Confirmadas.Should().Be(1);
        _repositorio.Contratos.Select(c => c.CentroId).Should().Equal(ids.Reverse());
        foreach (var contrato in _repositorio.Contratos)
        {
            contrato.ClienteEmpresarialId.Should().Be(alta.Primero.ClienteEmpresarialId);
            contrato.EmpresaContratistaId.Should().Be(alta.Primero.EmpresaContratistaId);
            contrato.FechaInicio.Should().Be(alta.Primero.FechaInicio);
            contrato.FechaFin.Should().Be(alta.Primero.FechaFin);
            // La nota pertenece al primer Centro de Trabajo elegido, aunque se guarde el último.
            contrato.Notas.Should().Be(contrato.CentroId == alta.Primero.CentroId ? alta.Primero.Notas : null);
            contrato.Condiciones.Should().BeEquivalentTo(alta.Primero.Condiciones!.ADominio().Valor);
            contrato.ContactoNombre.Should().Be(ContactoNombre);
            contrato.ContactoCorreo.Should().Be(ContactoCorreo);
            contrato.Participaciones.Should().ContainSingle(p => p.EmpresaContratistaId == _contratista.Id);
        }
    }

    [Fact]
    public async Task Ni_el_validador_ni_el_handler_aceptan_una_seleccion_vacia_repetida_o_excesiva()
    {
        var maximo = CrearContratosAccesoCommand.MaximoCentros;
        var ids = Enumerable.Range(0, maximo + 1).Select(_ => Guid.NewGuid()).ToArray();
        var validador = new CrearContratosAccesoCommandValidator();
        validador.Validate(AltaAgrupada(ids[..maximo])).IsValid.Should().BeTrue();
        var transaccion = new TransaccionDeComandoFalsa();
        foreach (var alta in new[] { AltaAgrupada(_centro.Id), AltaAgrupada(_centro.Id, Guid.Empty),
                     AltaAgrupada(_centro.Id, _centro.Id), AltaAgrupada(ids) })
        {
            validador.Validate(alta).Errors.Should().Contain(e => e.PropertyName == nameof(alta.CentrosAdicionales));
            (await CrearAgrupada(transaccion).Handle(alta, CancellationToken.None)).EsFallido.Should().BeTrue();
        }
        transaccion.Ejecutadas.Should().Be(0);
        _repositorio.Contratos.Should().BeEmpty();
    }

    [Fact]
    public void La_validacion_agrupada_conserva_los_errores_de_campo_del_alta_individual()
    {
        var alta = AltaAgrupada(_centro.Id, Guid.NewGuid());
        var primero = alta.Primero with { ContactoCorreo = null, FechaFin = Inicio.AddDays(-1) };
        new CrearContratosAccesoCommandValidator().Validate(alta with { Primero = primero }).Errors.Select(e => e.PropertyName)
            .Should().Contain([nameof(primero.ContactoCorreo), nameof(primero.FechaFin)]);
    }

    [Fact]
    public async Task La_denegacion_no_distingue_un_Centro_fuera_de_Cartera_de_uno_inexistente_o_de_baja()
    {
        var baja = new Centro(_cliente.Id, _cliente.Id, "Planta de baja");
        baja.MarcarComoEliminado(_usuario);
        _centros.ListaCentros.Add(baja);
        var transaccion = new TransaccionDeComandoFalsa();
        var handler = CrearAgrupada(transaccion);
        var inexistente = await handler.Handle(AltaAgrupada(_centro.Id, Guid.NewGuid()), CancellationToken.None);
        inexistente.EsFallido.Should().BeTrue();
        CrearContratosAccesoCommand.IndiceDelFallo(inexistente.Error).Should().Be(1);
        foreach (var centro in new[] { baja, _centroDeOtroCliente })
        {
            var resultado = await handler.Handle(AltaAgrupada(_centro.Id, centro.Id), CancellationToken.None);
            resultado.EsFallido.Should().BeTrue();
            resultado.Error.Codigo.Should().Be(inexistente.Error.Codigo);
            resultado.Error.Mensaje.Should().Be(inexistente.Error.Mensaje).And.NotContain(centro.Id.ToString()).And.NotContain(centro.Nombre);
        }
        transaccion.Deshechas.Should().Be(3);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task El_alta_agrupada_no_atribuye_a_un_Centro_el_rechazo_de_una_Empresa_comun(bool empresaContratistaDeBaja)
    {
        var sur = new Centro(_cliente.Id, _cliente.Id, "Planta sur");
        _centros.ListaCentros.Add(sur);
        if (empresaContratistaDeBaja)
            _contratista.MarcarComoEliminado(_usuario);
        var cartera = empresaContratistaDeBaja ? AlcanceSinAcceso(_cliente.Id) : AlcanceSinAcceso();
        var alta = AltaAgrupada(_centro.Id, sur.Id);
        var transaccion = new TransaccionDeComandoFalsa();

        var individual = await Crear(cartera).Handle(alta.Primero, CancellationToken.None);
        var agrupada = await CrearAgrupada(transaccion, cartera).Handle(alta, CancellationToken.None);

        individual.Error.Codigo.Should().Be("ContratoAcceso.CentroNoEncontrado");
        individual.Error.Mensaje.Should().Be("No encontramos el Centro de trabajo o la Empresa contratista seleccionados.");
        agrupada.Error.Codigo.Should().Be(individual.Error.Codigo);
        agrupada.Error.Mensaje.Should().Be(individual.Error.Mensaje);
        CrearContratosAccesoCommand.IndiceDelFallo(agrupada.Error).Should().BeNull();
        transaccion.Deshechas.Should().Be(1);
        _unitOfWork.VecesGuardado.Should().Be(0);
    }

    [Fact]
    public async Task Dos_Clientes_empresariales_visibles_no_se_pueden_mezclar()
    {
        var transaccion = new TransaccionDeComandoFalsa();
        var resultado = await CrearAgrupada(transaccion, new AlcanceDatosServiceFalso())
            .Handle(AltaAgrupada(_centroDeOtroCliente.Id, _centro.Id), CancellationToken.None);

        resultado.EsFallido.Should().BeTrue();
        CrearContratosAccesoCommand.IndiceDelFallo(resultado.Error).Should().Be(0);
        transaccion.Deshechas.Should().Be(1);
    }

    [Fact]
    public async Task Crear_con_el_Cliente_empresarial_visible_guarda_el_contrato()
    {
        var transaccion = new TransaccionDeComandoFalsa();
        var resultado = await Crear(AlcanceSinAcceso(_cliente.Id), transaccion).Handle(
            new CrearContratoAccesoCommand(_cliente.Id, _centro.Id, _contratista.Id, Inicio, null, null, ContactoNombre: ContactoNombre, ContactoCorreo: ContactoCorreo), CancellationToken.None);

        resultado.EsExitoso.Should().BeTrue();
        transaccion.Confirmadas.Should().Be(1);
        var guardado = _repositorio.Contratos.Should().ContainSingle().Subject;
        guardado.Id.Should().Be(resultado.Valor);
        guardado.EmpresaContratistaId.Should().Be(_contratista.Id);
        guardado.ContactoNombre.Should().Be(ContactoNombre);
        guardado.ContactoCorreo.Should().Be(ContactoCorreo);
        _unitOfWork.VecesGuardado.Should().Be(1);
    }

    // B-06 (DECISION_LOG 2026-11-13): el contacto de la Empresa contratista es obligatorio en el alta, también si el comando
    // llega al handler sin pasar por el validador del pipeline.
    [Theory]
    [InlineData(null, "administracion@contratista.example", "ContratoAcceso.ContactoNombreObligatorio")]
    [InlineData("   ", "administracion@contratista.example", "ContratoAcceso.ContactoNombreObligatorio")]
    [InlineData("Javier Lacasa Pérez", null, "ContratoAcceso.ContactoCorreoObligatorio")]
    [InlineData("Javier Lacasa Pérez", " ", "ContratoAcceso.ContactoCorreoObligatorio")]
    public async Task Crear_sin_el_contacto_completo_falla_sin_guardar(string? nombre, string? correo, string codigo)
    {
        var resultado = await Crear(AlcanceSinAcceso(_cliente.Id)).Handle(
            new CrearContratoAccesoCommand(_cliente.Id, _centro.Id, _contratista.Id, Inicio, null, null,
                ContactoNombre: nombre, ContactoCorreo: correo), CancellationToken.None);

        resultado.EsFallido.Should().BeTrue();
        resultado.Error.Codigo.Should().Be(codigo);
        _repositorio.Contratos.Should().BeEmpty();
        _unitOfWork.VecesGuardado.Should().Be(0);
    }

    [Fact]
    public async Task Crear_guarda_el_contacto_recortado()
    {
        var resultado = await Crear(AlcanceSinAcceso(_cliente.Id)).Handle(
            new CrearContratoAccesoCommand(_cliente.Id, _centro.Id, _contratista.Id, Inicio, null, null,
                ContactoNombre: "  Javier Lacasa Pérez ", ContactoCorreo: " administracion@contratista.example  "), CancellationToken.None);

        resultado.EsExitoso.Should().BeTrue();
        var guardado = _repositorio.Contratos.Should().ContainSingle().Subject;
        guardado.ContactoNombre.Should().Be("Javier Lacasa Pérez");
        guardado.ContactoCorreo.Should().Be("administracion@contratista.example");
    }

    [Theory]
    [InlineData(true, "ContratoAcceso.ContactoNombreDemasiadoLargo")]
    [InlineData(false, "ContratoAcceso.ContactoCorreoDemasiadoLargo")]
    public async Task Crear_con_un_contacto_demasiado_largo_falla_sin_guardar(bool nombreLargo, string codigo)
    {
        var nombre = nombreLargo ? new string('a', ContratoAcceso.LongitudMaximaContactoNombre + 1) : ContactoNombre;
        var correo = nombreLargo ? ContactoCorreo : new string('a', ContratoAcceso.LongitudMaximaContactoCorreo + 1);
        var resultado = await Crear(AlcanceSinAcceso(_cliente.Id)).Handle(
            new CrearContratoAccesoCommand(_cliente.Id, _centro.Id, _contratista.Id, Inicio, null, null,
                ContactoNombre: nombre, ContactoCorreo: correo),
            CancellationToken.None);

        resultado.Error.Codigo.Should().Be(codigo);
        _unitOfWork.VecesGuardado.Should().Be(0);
    }

    [Theory]
    [InlineData(null, ContactoCorreo, nameof(CrearContratoAccesoCommand.ContactoNombre))]
    [InlineData("", ContactoCorreo, nameof(CrearContratoAccesoCommand.ContactoNombre))]
    [InlineData(ContactoNombre, null, nameof(CrearContratoAccesoCommand.ContactoCorreo))]
    [InlineData(ContactoNombre, "  ", nameof(CrearContratoAccesoCommand.ContactoCorreo))]
    [InlineData(ContactoNombre, "no-es-un-correo", nameof(CrearContratoAccesoCommand.ContactoCorreo))]
    public void El_validador_exige_el_contacto_con_un_correo_valido(string? nombre, string? correo, string campo)
    {
        var errores = new CrearContratoAccesoCommandValidator()
            .Validate(new CrearContratoAccesoCommand(_cliente.Id, _centro.Id, _contratista.Id, Inicio, null, null,
                ContactoNombre: nombre, ContactoCorreo: correo))
            .Errors;

        errores.Should().ContainSingle().Which.PropertyName.Should().Be(campo);
    }

    [Fact]
    public void El_validador_acepta_el_contacto_completo()
    {
        new CrearContratoAccesoCommandValidator()
            .Validate(new CrearContratoAccesoCommand(_cliente.Id, _centro.Id, _contratista.Id, Inicio, null, null,
                ContactoNombre: ContactoNombre, ContactoCorreo: ContactoCorreo))
            .IsValid.Should().BeTrue();
    }

    // Revisión Codex 6.3, ronda 1: validador, handler y dominio aplican la misma regla de correo (CorreoDeContacto) y miden
    // las longitudes después de recortar. Cada entrada se prueba en las tres capas (la del dominio, en ContratoAccesoTests).
    public static TheoryData<string> CorreosNoValidos => new()
    {
        "ana maria@empresa.example",
        "ana@empresa .example",
        "ana\tmaria@empresa.example",
        "sin-arroba",
        "@empresa.example",
        "ana@",
        "ana@@empresa.example",
        "ana@empresa@example",
    };

    /// <summary>Un correo válido de exactamente <see cref="ContratoAcceso.LongitudMaximaContactoCorreo"/> caracteres.</summary>
    private static string CorreoDeLongitudMaxima(int extra = 0) =>
        new string('a', ContratoAcceso.LongitudMaximaContactoCorreo + extra - "@contratista.example".Length) + "@contratista.example";

    [Theory]
    [MemberData(nameof(CorreosNoValidos))]
    public async Task Crear_con_un_correo_del_contacto_no_valido_falla_sin_guardar(string correo)
    {
        var resultado = await Crear(AlcanceSinAcceso(_cliente.Id)).Handle(
            new CrearContratoAccesoCommand(_cliente.Id, _centro.Id, _contratista.Id, Inicio, null, null,
                ContactoNombre: ContactoNombre, ContactoCorreo: correo), CancellationToken.None);

        resultado.EsFallido.Should().BeTrue();
        resultado.Error.Codigo.Should().Be("ContratoAcceso.ContactoCorreoNoValido");
        _repositorio.Contratos.Should().BeEmpty();
        _unitOfWork.VecesGuardado.Should().Be(0);
    }

    [Theory]
    [MemberData(nameof(CorreosNoValidos))]
    public void El_validador_rechaza_un_correo_del_contacto_no_valido(string correo)
    {
        var errores = new CrearContratoAccesoCommandValidator()
            .Validate(new CrearContratoAccesoCommand(_cliente.Id, _centro.Id, _contratista.Id, Inicio, null, null,
                ContactoNombre: ContactoNombre, ContactoCorreo: correo))
            .Errors;

        var error = errores.Should().ContainSingle().Subject;
        error.PropertyName.Should().Be(nameof(CrearContratoAccesoCommand.ContactoCorreo));
        error.ErrorMessage.Should().Be(ContratoAccesoErrores.ContactoCorreoNoValido.Mensaje);
    }

    [Fact]
    public async Task Crear_mide_la_longitud_del_contacto_despues_de_recortar()
    {
        var nombre = "  " + new string('a', ContratoAcceso.LongitudMaximaContactoNombre) + " ";
        var correo = " " + CorreoDeLongitudMaxima() + "  ";

        var resultado = await Crear(AlcanceSinAcceso(_cliente.Id)).Handle(
            new CrearContratoAccesoCommand(_cliente.Id, _centro.Id, _contratista.Id, Inicio, null, null,
                ContactoNombre: nombre, ContactoCorreo: correo), CancellationToken.None);

        resultado.EsExitoso.Should().BeTrue("recortados, nombre y correo caben justo en sus columnas");
        var guardado = _repositorio.Contratos.Should().ContainSingle().Subject;
        guardado.ContactoNombre.Should().HaveLength(ContratoAcceso.LongitudMaximaContactoNombre);
        guardado.ContactoCorreo.Should().HaveLength(ContratoAcceso.LongitudMaximaContactoCorreo);
    }

    [Fact]
    public async Task Crear_con_un_correo_valido_que_recortado_no_cabe_falla_por_longitud()
    {
        var resultado = await Crear(AlcanceSinAcceso(_cliente.Id)).Handle(
            new CrearContratoAccesoCommand(_cliente.Id, _centro.Id, _contratista.Id, Inicio, null, null,
                ContactoNombre: ContactoNombre, ContactoCorreo: " " + CorreoDeLongitudMaxima(extra: 1) + " "), CancellationToken.None);

        resultado.Error.Codigo.Should().Be("ContratoAcceso.ContactoCorreoDemasiadoLargo");
        _unitOfWork.VecesGuardado.Should().Be(0);
    }

    [Fact]
    public void El_validador_mide_la_longitud_del_contacto_despues_de_recortar()
    {
        var nombre = "  " + new string('a', ContratoAcceso.LongitudMaximaContactoNombre) + " ";
        var correo = " " + CorreoDeLongitudMaxima() + "  ";

        new CrearContratoAccesoCommandValidator()
            .Validate(new CrearContratoAccesoCommand(_cliente.Id, _centro.Id, _contratista.Id, Inicio, null, null,
                ContactoNombre: nombre, ContactoCorreo: correo))
            .IsValid.Should().BeTrue("los espacios de los extremos no cuentan: el dominio guarda el valor recortado");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void El_validador_rechaza_un_contacto_que_recortado_no_cabe(bool nombreLargo)
    {
        var nombre = nombreLargo ? " " + new string('a', ContratoAcceso.LongitudMaximaContactoNombre + 1) + " " : ContactoNombre;
        var correo = nombreLargo ? ContactoCorreo : " " + CorreoDeLongitudMaxima(extra: 1) + " ";

        var error = new CrearContratoAccesoCommandValidator()
            .Validate(new CrearContratoAccesoCommand(_cliente.Id, _centro.Id, _contratista.Id, Inicio, null, null,
                ContactoNombre: nombre, ContactoCorreo: correo))
            .Errors.Should().ContainSingle().Subject;

        error.PropertyName.Should().Be(nombreLargo
            ? nameof(CrearContratoAccesoCommand.ContactoNombre) : nameof(CrearContratoAccesoCommand.ContactoCorreo));
        error.ErrorMessage.Should().Be(nombreLargo
            ? ContratoAccesoErrores.ContactoNombreDemasiadoLargo.Mensaje : ContratoAccesoErrores.ContactoCorreoDemasiadoLargo.Mensaje);
    }

    [Fact]
    public async Task Crear_con_un_Cliente_empresarial_fuera_de_alcance_responde_no_encontrado_sin_guardar()
    {
        var resultado = await Crear(AlcanceSinAcceso(_otroCliente.Id)).Handle(
            new CrearContratoAccesoCommand(_cliente.Id, _centro.Id, _contratista.Id, Inicio, null, null, ContactoNombre: ContactoNombre, ContactoCorreo: ContactoCorreo), CancellationToken.None);

        resultado.EsFallido.Should().BeTrue();
        resultado.Error.Codigo.Should().Be("ContratoAcceso.CentroNoEncontrado",
            "el mismo error que un Centro inexistente: no revela que el Cliente empresarial existe");
        _repositorio.Contratos.Should().BeEmpty();
        _unitOfWork.VecesGuardado.Should().Be(0);
    }

    [Fact]
    public async Task Crear_con_un_Centro_inexistente_responde_el_mismo_no_encontrado()
    {
        var resultado = await Crear(AlcanceSinAcceso(_cliente.Id)).Handle(
            new CrearContratoAccesoCommand(_cliente.Id, Guid.NewGuid(), _contratista.Id, Inicio, null, null, ContactoNombre: ContactoNombre, ContactoCorreo: ContactoCorreo), CancellationToken.None);

        resultado.Error.Codigo.Should().Be("ContratoAcceso.CentroNoEncontrado");
        _unitOfWork.VecesGuardado.Should().Be(0);
    }

    [Fact]
    public async Task Crear_con_el_Centro_de_otro_Cliente_empresarial_falla_sin_guardar()
    {
        // Con acceso total: el rechazo no depende de la cartera sino de que el Centro no es del Cliente empresarial.
        var resultado = await Crear(new AlcanceDatosServiceFalso()).Handle(
            new CrearContratoAccesoCommand(_cliente.Id, _centroDeOtroCliente.Id, _contratista.Id, Inicio, null, null, ContactoNombre: ContactoNombre, ContactoCorreo: ContactoCorreo), CancellationToken.None);

        resultado.EsFallido.Should().BeTrue();
        resultado.Error.Codigo.Should().Be("ContratoAcceso.CentroNoPerteneceACliente");
        _repositorio.Contratos.Should().BeEmpty();
        _unitOfWork.VecesGuardado.Should().Be(0);
    }

    [Fact]
    public async Task Crear_con_el_Centro_de_un_Cliente_empresarial_que_no_ves_responde_no_encontrado_sin_guardar()
    {
        // El actor ve al Cliente empresarial del comando pero no al titular del Centro: «no pertenece» confirmaría que el
        // Centro existe.
        var resultado = await Crear(AlcanceSinAcceso(_cliente.Id)).Handle(
            new CrearContratoAccesoCommand(_cliente.Id, _centroDeOtroCliente.Id, _contratista.Id, Inicio, null, null, ContactoNombre: ContactoNombre, ContactoCorreo: ContactoCorreo), CancellationToken.None);

        resultado.Error.Codigo.Should().Be("ContratoAcceso.CentroNoEncontrado");
        _repositorio.Contratos.Should().BeEmpty();
        _unitOfWork.VecesGuardado.Should().Be(0);
    }

    [Fact]
    public async Task Crear_con_un_Centro_fuera_de_alcance_responde_no_encontrado_aunque_veas_al_Cliente_empresarial()
    {
        var alcance = new AlcanceDatosServiceFalso(tieneAccesoTotal: false, clienteIdsVisibles: [_cliente.Id], centroIdsVisibles: []);

        var resultado = await Crear(alcance).Handle(
            new CrearContratoAccesoCommand(_cliente.Id, _centro.Id, _contratista.Id, Inicio, null, null, ContactoNombre: ContactoNombre, ContactoCorreo: ContactoCorreo), CancellationToken.None);

        resultado.Error.Codigo.Should().Be("ContratoAcceso.CentroNoEncontrado");
        _repositorio.Contratos.Should().BeEmpty();
        _unitOfWork.VecesGuardado.Should().Be(0);
    }

    [Fact]
    public async Task Crear_con_el_Centro_de_otro_Cliente_empresarial_visible_responde_no_pertenece()
    {
        var alcance = new AlcanceDatosServiceFalso(tieneAccesoTotal: false, clienteIdsVisibles: [_cliente.Id, _otroCliente.Id]);

        var resultado = await Crear(alcance).Handle(
            new CrearContratoAccesoCommand(_cliente.Id, _centroDeOtroCliente.Id, _contratista.Id, Inicio, null, null, ContactoNombre: ContactoNombre, ContactoCorreo: ContactoCorreo), CancellationToken.None);

        resultado.Error.Codigo.Should().Be("ContratoAcceso.CentroNoPerteneceACliente");
        _unitOfWork.VecesGuardado.Should().Be(0);
    }

    [Fact]
    public async Task Crear_con_la_Empresa_contratista_igual_al_Cliente_empresarial_responde_el_mismo_no_encontrado()
    {
        var comando = new CrearContratoAccesoCommand(_cliente.Id, _centro.Id, _cliente.Id, Inicio, null, null);

        new CrearContratoAccesoCommandValidator().Validate(comando).IsValid.Should().BeFalse();
        var resultado = await Crear(new AlcanceDatosServiceFalso()).Handle(comando, CancellationToken.None);

        resultado.Error.Codigo.Should().Be("ContratoAcceso.CentroNoEncontrado");
        _repositorio.Contratos.Should().BeEmpty();
        _unitOfWork.VecesGuardado.Should().Be(0);
    }

    [Fact]
    public async Task Crear_con_una_Empresa_contratista_que_no_existe_en_el_Tenant_responde_el_mismo_no_encontrado()
    {
        var resultado = await Crear(new AlcanceDatosServiceFalso()).Handle(
            new CrearContratoAccesoCommand(_cliente.Id, _centro.Id, Guid.NewGuid(), Inicio, null, null, ContactoNombre: ContactoNombre, ContactoCorreo: ContactoCorreo), CancellationToken.None);

        resultado.Error.Codigo.Should().Be("ContratoAcceso.CentroNoEncontrado",
            "el mismo error que un Centro inexistente: no revela qué Empresas hay en el Tenant");
        _repositorio.Contratos.Should().BeEmpty();
        _unitOfWork.VecesGuardado.Should().Be(0);
    }

    [Fact]
    public async Task Crear_con_una_Empresa_contratista_dada_de_baja_responde_el_mismo_no_encontrado()
    {
        _contratista.MarcarComoEliminado(Guid.NewGuid());

        var resultado = await Crear(new AlcanceDatosServiceFalso()).Handle(
            new CrearContratoAccesoCommand(_cliente.Id, _centro.Id, _contratista.Id, Inicio, null, null, ContactoNombre: ContactoNombre, ContactoCorreo: ContactoCorreo), CancellationToken.None);

        resultado.Error.Codigo.Should().Be("ContratoAcceso.CentroNoEncontrado");
        _repositorio.Contratos.Should().BeEmpty();
        _unitOfWork.VecesGuardado.Should().Be(0);
    }

    [Fact]
    public void El_validador_rechaza_un_fin_anterior_al_inicio()
    {
        new CrearContratoAccesoCommandValidator()
            .Validate(new CrearContratoAccesoCommand(_cliente.Id, _centro.Id, _contratista.Id, Inicio, Inicio.AddDays(-1), null))
            .IsValid.Should().BeFalse();
    }

    // ── Escrituras sobre un contrato existente ────────────────────────────────────────

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Actualizar_en_otro_Tenant_preserva_fin_y_notas_sin_revelar_la_version(bool versionVigente)
    {
        var contrato = TenantDeEntidad.Fijar(ContratoExistente(), Guid.NewGuid());
        var version = contrato.Version;
        var comando = new ActualizarContratoAccesoCommand(contrato.Id, Inicio.AddDays(10), CambioNotasContrato.Fijar("Cambio de nota"),
            versionVigente ? version : Guid.NewGuid());

        var resultado = await Actualizar(CarteraDeRenovacion()).Handle(comando, default);

        resultado.EsFallido.Should().BeTrue();
        resultado.Error.Should().Be(ContratoAccesoErrores.NoEncontrado);
        contrato.FechaFin.Should().BeNull();
        contrato.Notas.Should().Be("Nota");
        contrato.HistorialVigencia.Should().BeEmpty();
        contrato.Version.Should().Be(version);
        _unitOfWork.VecesGuardado.Should().Be(0);
    }

    [Fact]
    public async Task Actualizar_fuera_de_alcance_falla_sin_tocarlo()
    {
        var contrato = ContratoExistente();

        var resultado = await Actualizar(AlcanceSinAcceso())
            .Handle(new ActualizarContratoAccesoCommand(contrato.Id, Inicio.AddDays(10), CambioNotasContrato.Fijar("Cambiada"), contrato.Version), CancellationToken.None);

        resultado.Error.Codigo.Should().Be("ContratoAcceso.NoEncontrado");
        contrato.FechaFin.Should().BeNull();
        contrato.Notas.Should().Be("Nota");
        _unitOfWork.VecesGuardado.Should().Be(0);
    }

    [Fact]
    public async Task Actualizar_sin_version_vista_falla_con_VersionRequerida_sin_tocarlo_y_sin_revelar_contratos_ajenos()
    {
        var contrato = ContratoExistente();

        var propio = await Actualizar(CarteraDeRenovacion())
            .Handle(new ActualizarContratoAccesoCommand(contrato.Id, Inicio.AddDays(10), CambioNotasContrato.Fijar("Cambiada"), Guid.Empty), CancellationToken.None);
        var ajeno = await Actualizar(AlcanceSinAcceso())
            .Handle(new ActualizarContratoAccesoCommand(contrato.Id, Inicio.AddDays(10), CambioNotasContrato.Fijar("Cambiada"), Guid.Empty), CancellationToken.None);

        propio.Error.Codigo.Should().Be("ContratoAcceso.VersionRequerida");
        ajeno.Error.Codigo.Should().Be("ContratoAcceso.NoEncontrado", "la versión ausente no debe revelar que el contrato existe");
        contrato.FechaFin.Should().BeNull();
        contrato.Notas.Should().Be("Nota");
        _unitOfWork.VecesGuardado.Should().Be(0);
    }

    [Fact]
    public async Task Renovar_sin_version_vista_falla_con_VersionRequerida_sin_tocarlo_y_sin_revelar_contratos_ajenos()
    {
        var contrato = ContratoConFin();

        var propio = await Renovar(CarteraDeRenovacion())
            .Handle(new RenovarContratoAccesoCommand(contrato.Id, Inicio.AddDays(60), Guid.Empty), CancellationToken.None);
        var ajeno = await Renovar(AlcanceSinAcceso())
            .Handle(new RenovarContratoAccesoCommand(contrato.Id, Inicio.AddDays(60), Guid.Empty), CancellationToken.None);

        propio.Error.Codigo.Should().Be("ContratoAcceso.VersionRequerida");
        ajeno.Error.Codigo.Should().Be("ContratoAcceso.NoEncontrado");
        contrato.FechaFin.Should().Be(Inicio.AddDays(30));
        contrato.HistorialVigencia.Should().BeEmpty();
        _unitOfWork.VecesGuardado.Should().Be(0);
    }

    [Fact]
    public async Task Actualizar_dentro_del_alcance_cambia_fin_y_notas_y_guarda()
    {
        var contrato = ContratoExistente();

        var resultado = await Actualizar(CarteraDeRenovacion())
            .Handle(new ActualizarContratoAccesoCommand(contrato.Id, Inicio.AddDays(10), CambioNotasContrato.Fijar("Cambiada"), contrato.Version), CancellationToken.None);

        resultado.EsExitoso.Should().BeTrue();
        contrato.FechaFin.Should().Be(Inicio.AddDays(10));
        contrato.Notas.Should().Be("Cambiada");
        var cambio = contrato.HistorialVigencia.Should().ContainSingle().Subject;
        cambio.Origen.Should().Be(OrigenCambioVigencia.Edicion);
        cambio.RegistradoPorUsuarioId.Should().Be(_usuario, "el historial guarda quién cambió el fin");
        _unitOfWork.VecesGuardado.Should().Be(1);
    }

    [Fact]
    public async Task Editar_el_fin_sin_ver_las_notas_las_conserva()
    {
        var contrato = ContratoExistente();
        var resultado = await Actualizar(CarteraDeRenovacion(), notasVisibles: false)
            .Handle(new(contrato.Id, Inicio, CambioNotasContrato.Conservar, contrato.Version), CancellationToken.None);

        resultado.EsExitoso.Should().BeTrue();
        contrato.FechaFin.Should().Be(Inicio);
        contrato.Notas.Should().Be("Nota");
        _unitOfWork.VecesGuardado.Should().Be(1);
    }

    [Theory]
    [InlineData("Otra")]
    [InlineData("Nota")]
    [InlineData(null)]
    public async Task Sin_ver_las_notas_pedir_fijarlas_rechaza_tambien_el_cambio_de_fin(string? valor)
    {
        var contrato = ContratoExistente();
        var resultado = await Actualizar(CarteraDeRenovacion(), notasVisibles: false)
            .Handle(new(contrato.Id, Inicio, CambioNotasContrato.Fijar(valor), contrato.Version), CancellationToken.None);

        resultado.Error.Codigo.Should().Be("ContratoAcceso.NotasNoVisibles");
        contrato.FechaFin.Should().BeNull();
        contrato.HistorialVigencia.Should().BeEmpty();
        contrato.Notas.Should().Be("Nota");
        _unitOfWork.VecesGuardado.Should().Be(0);
    }

    [Fact]
    public async Task Vaciar_las_notas_visibles_no_cambia_su_visibilidad()
    {
        var contrato = ContratoExistente();
        var resultado = await Actualizar(CarteraDeRenovacion())
            .Handle(new(contrato.Id, null, CambioNotasContrato.Fijar(null), contrato.Version), CancellationToken.None);

        resultado.EsExitoso.Should().BeTrue();
        contrato.Notas.Should().BeNull();
        ContratoAccesoDto.Desde(contrato, Inicio, conNotaInterna: true).NotasVisibles.Should().BeTrue();
        ContratoAccesoDto.Desde(contrato, Inicio, conNotaInterna: false).NotasVisibles.Should().BeFalse();
        _unitOfWork.VecesGuardado.Should().Be(1);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Una_version_antigua_o_un_contrato_cerrado_impiden_cambiar_el_fin_y_vaciar_las_notas(bool cerrado)
    {
        var contrato = ContratoExistente();
        var version = contrato.Version;
        if (cerrado)
            contrato.Finalizar(Inicio);
        else
            contrato.AnadirParticipacion(Guid.NewGuid(), Inicio);

        var resultado = await Actualizar(CarteraDeRenovacion())
            .Handle(new(contrato.Id, Inicio, CambioNotasContrato.Fijar(null), cerrado ? contrato.Version : version), CancellationToken.None);

        resultado.Error.Codigo.Should().Be(cerrado ? "ContratoAcceso.TransicionNoPermitida" : ConcurrenciaOptimista.CodigoConflicto);
        contrato.Notas.Should().Be("Nota");
        contrato.FechaFin.Should().BeNull();
        _unitOfWork.VecesGuardado.Should().Be(0);
    }

    [Fact]
    public async Task Actualizar_sin_usuario_no_guarda()
    {
        var contrato = ContratoExistente();

        var resultado = await new ActualizarContratoAccesoCommandHandler(
                _repositorio, CarteraDeRenovacion(), _unitOfWork, new CurrentUserServiceFalso(null), AntesDelInicio, new AutorizacionInboundQuePermite(),
                new PoliticaNotaInternaFalsa(true), new TransaccionDeComandoFalsa(),
                new InvalidadorAlcanceInerte(), ConsultasDeEdicion(), new Configuracion.TenantActualFijo(_tenant))
            .Handle(new ActualizarContratoAccesoCommand(contrato.Id, Inicio.AddDays(10), CambioNotasContrato.Fijar("Cambiada"), contrato.Version), CancellationToken.None);

        resultado.EsFallido.Should().BeTrue();
        contrato.FechaFin.Should().BeNull();
        _unitOfWork.VecesGuardado.Should().Be(0);
    }

    [Fact]
    public async Task Actualizar_con_un_fin_anterior_al_inicio_responde_FechaFinInvalida_sin_guardar()
    {
        var contrato = ContratoExistente();

        var resultado = await Actualizar(CarteraDeRenovacion())
            .Handle(new ActualizarContratoAccesoCommand(contrato.Id, Inicio.AddDays(-1), CambioNotasContrato.Fijar("Cambiada"), contrato.Version), CancellationToken.None);

        resultado.Error.Codigo.Should().Be("ContratoAcceso.FechaFinInvalida");
        contrato.FechaFin.Should().BeNull();
        contrato.Notas.Should().Be("Nota");
        _unitOfWork.VecesGuardado.Should().Be(0);
    }

    [Fact]
    public async Task Actualizar_a_un_fin_anterior_a_una_Participacion_responde_FechaFinInvalida_con_el_mensaje_generico_sin_guardar()
    {
        // El rechazo no revela la Participación. La ficha solo usa datos de la lectura autorizada.
        var contrato = ContratoExistente();
        var posterior = contrato.AnadirParticipacion(Guid.NewGuid(), Inicio.AddDays(20));

        var resultado = await Actualizar(CarteraDeRenovacion())
            .Handle(new ActualizarContratoAccesoCommand(contrato.Id, Inicio.AddDays(10), CambioNotasContrato.Fijar("Cambiada"), contrato.Version), CancellationToken.None);

        resultado.Error.Should().Be(ContratoAccesoErrores.FinAnteriorAUnaParticipacion);
        resultado.Error.Codigo.Should().Be("ContratoAcceso.FechaFinInvalida");
        resultado.Error.Mensaje.Should().Be(ContratoAccesoErrores.VersionRequerida.Mensaje)
            .And.NotContain(posterior.Id.ToString());
        contrato.FechaFin.Should().BeNull();
        contrato.Notas.Should().Be("Nota");
        _unitOfWork.VecesGuardado.Should().Be(0);
    }

    [Fact]
    public async Task Cerrar_fuera_de_alcance_falla_sin_tocarlo()
    {
        var contrato = ContratoExistente();

        var resultado = await Cerrar(DespuesDelInicio, new BandejaSalidaFalsa(), AlcanceSinAcceso())
            .Handle(new CerrarContratoAccesoCommand(contrato.Id, Inicio.AddDays(5), contrato.Version), CancellationToken.None);

        resultado.Error.Codigo.Should().Be("ContratoAcceso.NoEncontrado");
        contrato.EstaAbierto.Should().BeTrue();
        _unitOfWork.VecesGuardado.Should().Be(0);
    }

    [Fact]
    public void Suspender_exige_el_identificador_del_contrato()
    {
        var orden = new CambiarSuspensionContratoAccesoCommand(Guid.Empty, AccionSuspensionContrato.Suspender, Guid.NewGuid());

        var resultado = new CambiarSuspensionContratoAccesoCommandValidator().Validate(orden);

        resultado.Errors.Should().ContainSingle().Which.PropertyName.Should().Be(nameof(orden.Id));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Suspender_exige_un_usuario_identificado(bool identificadorVacio)
    {
        var contrato = ContratoExistente();
        var usuario = new CurrentUserServiceFalso(identificadorVacio ? Guid.Empty : null);
        var handler = new CambiarSuspensionContratoAccesoCommandHandler(_repositorio, ConsultasDeEdicion(),
            new AlcanceDatosServiceFalso(), _unitOfWork, usuario, new AutorizacionInboundQuePermite(),
            new InvalidadorAlcanceInerte(), new TransaccionDeComandoFalsa(), _vigencias, _vigencias, TimeProvider.System);

        var resultado = await handler.Handle(new(contrato.Id, AccionSuspensionContrato.Suspender, contrato.Version), default);

        resultado.Error.Should().Be(ContratoAccesoErrores.SinUsuario);
        contrato.Estado.Should().Be(EstadoContratoAcceso.Activo);
        _unitOfWork.VecesGuardado.Should().Be(0);
    }

    [Fact]
    public async Task Suspender_revalida_el_centro_al_releer_el_contrato()
    {
        var contrato = ContratoExistente();
        var centros = new List<Guid> { _centro.Id };
        var cartera = new AlcanceDatosServiceFalso(false, [_cliente.Id], centroIdsVisibles: centros);
        var handler = new CambiarSuspensionContratoAccesoCommandHandler(_repositorio, ConsultasDeEdicion(),
            cartera, _unitOfWork, new CurrentUserServiceFalso(_usuario), new AutorizacionInboundQuePermite(),
            new RetiraCentroAlReleer(centros), new TransaccionDeComandoFalsa(), _vigencias, _vigencias, TimeProvider.System);

        var resultado = await handler.Handle(new(contrato.Id, AccionSuspensionContrato.Suspender, contrato.Version), default);

        centros.Should().BeEmpty();
        resultado.Error.Should().Be(ContratoAccesoErrores.NoEncontrado);
        contrato.Estado.Should().Be(EstadoContratoAcceso.Activo);
        _unitOfWork.VecesGuardado.Should().Be(0);
    }

    [Fact]
    public async Task Cerrar_suspender_y_reanudar_revalidan_la_capacidad_incluso_si_la_cartera_no_cambia()
    {
        var contrato = ContratoExistente();
        var cartera = new AlcanceDatosServiceFalso();
        var bandeja = new BandejaSalidaFalsa();
        var tx = new TransaccionDeComandoFalsa();
        var invalidador = new InvalidadorAlcanceInerte();
        var cierre = new CerrarContratoAccesoCommandHandler(_repositorio, cartera, _unitOfWork,
            new PierdeGestionAlEsperar(), bandeja, DespuesDelInicio, tx, invalidador, ConsultasDeEdicion());
        (await cierre.Handle(new(contrato.Id, Inicio.AddDays(5), contrato.Version), default))
            .Error.Should().Be(AutorizacionInboundErrores.SinCapacidad);
        var consultas = new ContratosAccesoQueryContextFalso();
        consultas.ListaContratos.Add(contrato);
        foreach (var accion in new[] { AccionSuspensionContrato.Suspender, AccionSuspensionContrato.Reanudar })
        {
            if (accion == AccionSuspensionContrato.Reanudar)
                contrato.Suspender();
            var estado = contrato.Estado;
            var cambio = new CambiarSuspensionContratoAccesoCommandHandler(_repositorio, consultas, cartera,
                _unitOfWork, new CurrentUserServiceFalso(_usuario), new PierdeGestionAlEsperar(), invalidador, tx, _vigencias, _vigencias, TimeProvider.System);
            (await cambio.Handle(new(contrato.Id, accion, contrato.Version), default))
                .Error.Should().Be(AutorizacionInboundErrores.SinCapacidad);
            contrato.Estado.Should().Be(estado);
        }
        contrato.FechaCierreReal.Should().BeNull();
        bandeja.Registrados.Should().BeEmpty();
        _unitOfWork.VecesGuardado.Should().Be(0);
    }

    [Fact]
    public async Task Solo_se_cuenta_la_Participacion_activa_del_contrato_visible_que_se_puede_gestionar()
    {
        var contrato = ContratoAcceso.Crear(_cliente.Id, _centro.Id, _contratista.Id,
            DiaDeNegocio.Hoy().AddDays(-10), null, null);
        var activa = contrato.AnadirParticipacion(Guid.NewGuid(), DiaDeNegocio.Hoy().AddDays(-1));
        var futura = contrato.AnadirParticipacion(Guid.NewGuid(), DiaDeNegocio.Hoy().AddDays(1));
        var contexto = new ContratosAccesoQueryContextFalso();
        contexto.ListaContratos.Add(TenantDeEntidad.Fijar(contrato, _tenant));

        async Task<EfectoRetiradaParticipacionDto?> LeerAsync(Guid? id, AlcanceDatosServiceFalso? cartera = null,
            CapacidadInbound? denegar = null)
        {
            var handler = new ObtenerContratoAccesoPorIdQueryHandler(contexto, cartera ?? AlcanceSinAcceso(_cliente.Id),
                new PoliticaNotaInternaFalsa(false), new PermisoRetirada(denegar));
            var ficha = await handler.Handle(new(contrato.Id) { ParticipacionARetirar = id }, CancellationToken.None);
            return ficha?.EfectoRetirada;
        }

        (await LeerAsync(null)).Should().BeNull();
        (await LeerAsync(Guid.NewGuid())).Should().BeNull();
        (await LeerAsync(futura.Id)).Should().BeNull();
        (await LeerAsync(activa.Id, denegar: CapacidadInbound.LeerInbound)).Should().BeNull();
        (await LeerAsync(activa.Id, denegar: CapacidadInbound.GestionarInbound)).Should().BeNull();
        (await LeerAsync(activa.Id, AlcanceSinAcceso(_otroCliente.Id))).Should().BeNull();
        (await LeerAsync(activa.Id, new(false, [_cliente.Id], centroIdsVisibles: []))).Should().BeNull();
        (await LeerAsync(activa.Id, new(false, [_cliente.Id], centroIdsVisibles: [_centro.Id], ladoDeGestion: false))).Should().BeNull();
        contexto.RecuentosRetirada.Should().BeEmpty();

        (await LeerAsync(activa.Id)).Should().Be(new EfectoRetiradaParticipacionDto(1, 1));
        contexto.RecuentosRetirada.Should().ContainSingle().Which.Should().Be((contrato.Id, activa.Id));
    }

    private sealed class PermisoRetirada(CapacidadInbound? denegada) : IAutorizacionInbound
    {
        public Task<bool> TieneAsync(CapacidadInbound capacidad, CancellationToken cancellationToken) =>
            Task.FromResult(capacidad != denegada);
    }

    private sealed class PierdeGestionAlEsperar : IAutorizacionInbound
    {
        private int _consultas;
        public Task<bool> TieneAsync(CapacidadInbound capacidad, CancellationToken cancellationToken) =>
            Task.FromResult(capacidad == CapacidadInbound.GestionarInbound && ++_consultas == 1);
    }

    [Fact]
    public async Task Cerrar_revalida_el_centro_despues_de_esperar_y_no_registra_el_hecho_si_se_perdio_la_cartera()
    {
        var contrato = ContratoExistente();
        var centros = new List<Guid> { _centro.Id };
        var cartera = new AlcanceDatosServiceFalso(false, [_cliente.Id], centroIdsVisibles: centros);
        var bandeja = new BandejaSalidaFalsa();
        var handler = new CerrarContratoAccesoCommandHandler(_repositorio, cartera, _unitOfWork,
            new AutorizacionInboundQuePermite(), bandeja, DespuesDelInicio, new TransaccionDeComandoFalsa(),
            new RetiraCentroAlReleer(centros), ConsultasDeEdicion());
        var orden = new CerrarContratoAccesoCommand(contrato.Id, Inicio.AddDays(5), contrato.Version);
        (await handler.Handle(orden, default)).Error.Should().Be(ContratoAccesoErrores.NoEncontrado);
        (await Cerrar(DespuesDelInicio, bandeja, new(ladoDeGestion: false)).Handle(orden, default))
            .Error.Should().Be(ContratoAccesoErrores.NoEncontrado);
        using (AmbitoComunicacionesSoloInbound.Fijar(acotada: true))
            (await Cerrar(DespuesDelInicio, bandeja).Handle(orden, default)).Error.Should().Be(ContratoAccesoErrores.NoEncontrado);
        contrato.FechaCierreReal.Should().BeNull();
        bandeja.Registrados.Should().BeEmpty();
        _unitOfWork.VecesGuardado.Should().Be(0);
    }

    private sealed class RetiraCentroAlReleer(List<Guid> centros) : IInvalidadorAlcance
    {
        private int _lecturas;
        public void Invalidar()
        {
            if (++_lecturas == 2)
                centros.Clear();
        }
    }

    /// <summary>
    /// La baja quita el Centro de los visibles de una cartera. Finalizar sigue al alcance de quien lo veía por su Cliente
    /// empresarial, y de nadie más.
    /// </summary>
    [Theory]
    [InlineData("su Cliente empresarial", true)]
    [InlineData("otro Cliente empresarial", false)]
    [InlineData("sin cartera", false)]
    [InlineData("usuario de portal", false)]
    [InlineData("Centro vigente que no ve", false)]
    [InlineData("Comunicaciones acotadas", false)]
    public async Task Con_el_Centro_de_baja_finaliza_solo_quien_lo_veia_antes(string quien, bool finaliza)
    {
        var contrato = ContratoExistente();
        if (quien != "Centro vigente que no ve")
            _centrosDeBaja.Add(_centro.Id);
        Guid[] clientes = quien switch { "otro Cliente empresarial" => [_otroCliente.Id], "sin cartera" => [], _ => [_cliente.Id] };
        var bandeja = new BandejaSalidaFalsa();
        using var ambito = AmbitoComunicacionesSoloInbound.Fijar(quien == "Comunicaciones acotadas");

        var resultado = await Cerrar(DespuesDelInicio, bandeja,
                new(false, clientes, centroIdsVisibles: [], ladoDeGestion: quien != "usuario de portal"))
            .Handle(new(contrato.Id, Inicio.AddDays(5), contrato.Version), default);

        resultado.EsExitoso.Should().Be(finaliza);
        if (!finaliza)
            resultado.Error.Should().Be(ContratoAccesoErrores.NoEncontrado);
        contrato.FechaCierreReal.HasValue.Should().Be(finaliza);
        bandeja.Registrados.Should().HaveCount(finaliza ? 1 : 0);
        _unitOfWork.VecesGuardado.Should().Be(finaliza ? 1 : 0);
    }

    [Fact]
    public async Task Con_el_Centro_de_baja_perder_la_cartera_durante_la_espera_impide_finalizar()
    {
        var contrato = ContratoExistente();
        _centrosDeBaja.Add(_centro.Id);
        var clientes = new List<Guid> { _cliente.Id };
        var bandeja = new BandejaSalidaFalsa();
        var handler = new CerrarContratoAccesoCommandHandler(_repositorio, new AlcanceDatosServiceFalso(false, clientes, centroIdsVisibles: []),
            _unitOfWork, new AutorizacionInboundQuePermite(), bandeja, DespuesDelInicio, new TransaccionDeComandoFalsa(),
            new RetiraCentroAlReleer(clientes), ConsultasDeEdicion());

        (await handler.Handle(new(contrato.Id, Inicio.AddDays(5), contrato.Version), default)).Error.Should().Be(ContratoAccesoErrores.NoEncontrado);

        clientes.Should().BeEmpty();
        contrato.FechaCierreReal.Should().BeNull();
        bandeja.Registrados.Should().BeEmpty();
        _unitOfWork.VecesGuardado.Should().Be(0);
    }

    /// <summary>Lo que no termina nada sigue negado con la misma cartera que sí puede finalizar.</summary>
    [Fact]
    public async Task Con_el_Centro_de_baja_esa_cartera_no_edita_no_renueva_ni_cambia_la_suspension()
    {
        var contrato = ContratoExistente();
        _centrosDeBaja.Add(_centro.Id);
        AlcanceDatosServiceFalso Cartera() => new(false, [_cliente.Id], centroIdsVisibles: []);
        var version = contrato.Version;

        (await Actualizar(Cartera()).Handle(new(contrato.Id, Inicio.AddDays(90), CambioNotasContrato.Fijar("Otra nota"), version), default))
            .Error.Should().Be(ContratoAccesoErrores.NoEncontrado);
        (await FijarCondiciones(Cartera()).Handle(new(contrato.Id, ConCupo, version), default))
            .Error.Should().Be(ContratoAccesoErrores.NoEncontrado);
        (await Renovar(Cartera()).Handle(new(contrato.Id, Inicio.AddDays(90), version), default))
            .Error.Should().Be(ContratoAccesoErrores.NoEncontrado);
        foreach (var accion in new[] { AccionSuspensionContrato.Suspender, AccionSuspensionContrato.Reanudar })
            (await new CambiarSuspensionContratoAccesoCommandHandler(_repositorio, ConsultasDeEdicion(), Cartera(), _unitOfWork,
                    new CurrentUserServiceFalso(_usuario), new AutorizacionInboundQuePermite(), new InvalidadorAlcanceInerte(), new TransaccionDeComandoFalsa(), _vigencias, _vigencias, TimeProvider.System)
                .Handle(new(contrato.Id, accion, version), default)).Error.Should().Be(ContratoAccesoErrores.NoEncontrado);

        contrato.Version.Should().Be(version);
        _unitOfWork.VecesGuardado.Should().Be(0);
    }

    [Fact]
    public async Task Cerrar_un_contrato_pendiente_de_confirmar_responde_TransicionNoPermitida_sin_guardar()
    {
        var contrato = ContratoAcceso.Crear(_cliente.Id, _centro.Id, _contratista.Id, Inicio, null, null, pendienteDeConfirmar: true);
        _repositorio.Agregar(contrato);

        var resultado = await Cerrar(DespuesDelInicio, new BandejaSalidaFalsa())
            .Handle(new CerrarContratoAccesoCommand(contrato.Id, Inicio.AddDays(5), contrato.Version), CancellationToken.None);

        resultado.Error.Codigo.Should().Be("ContratoAcceso.TransicionNoPermitida");
        contrato.Estado.Should().Be(EstadoContratoAcceso.PendienteDeConfirmar);
        contrato.FechaCierreReal.Should().BeNull();
        _unitOfWork.VecesGuardado.Should().Be(0);
    }

    [Fact]
    public async Task Cerrar_un_contrato_suspendido_que_aun_no_ha_empezado_responde_TransicionNoPermitida_sin_guardar()
    {
        // DECISION_LOG 2026-12-06 solo abre el Suspendido ya empezado: antes del inicio su baja es Eliminar, como hasta ahora.
        var contrato = ContratoExistente();
        contrato.Suspender();
        var bandeja = new BandejaSalidaFalsa();

        var resultado = await Cerrar(AntesDelInicio, bandeja)
            .Handle(new CerrarContratoAccesoCommand(contrato.Id, Inicio.AddDays(5), contrato.Version), CancellationToken.None);

        resultado.Error.Codigo.Should().Be("ContratoAcceso.TransicionNoPermitida");
        contrato.Estado.Should().Be(EstadoContratoAcceso.Suspendido);
        contrato.FechaCierreReal.Should().BeNull();
        contrato.VigenteEn(Inicio.AddDays(5)).Should().BeFalse();
        bandeja.Registrados.Should().BeEmpty();
        _unitOfWork.VecesGuardado.Should().Be(0);
    }

    // La cascada de finalizar es la misma desde Suspendido que desde Activo: la misma acción de auditoría y el mismo hecho
    // ContratoAccesoFinalizado, con el mismo payload, en el mismo guardado. Lo único distinto es que no le devuelve el acceso.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Cerrar_un_contrato_ya_empezado_tiene_la_misma_cascada_desde_Activo_que_desde_Suspendido(bool suspendido)
    {
        var contrato = ContratoExistente();
        if (suspendido)
            contrato.Suspender();
        var bandeja = new BandejaSalidaFalsa(() => _unitOfWork.VecesGuardado);
        var cierre = Inicio.AddDays(5);

        var resultado = await Cerrar(DespuesDelInicio, bandeja)
            .Handle(new CerrarContratoAccesoCommand(contrato.Id, cierre, contrato.Version), CancellationToken.None);

        resultado.EsExitoso.Should().BeTrue();
        _unitOfWork.VecesGuardado.Should().Be(1, "un solo guardado confirma el cierre y el hecho");
        var (evento, guardadosAlRegistrar) = bandeja.Registrados.Should().ContainSingle().Subject;
        guardadosAlRegistrar.Should().Be(0);
        evento.Should().Be(new ContratoAccesoFinalizado(contrato.Id, _centro.Id, _contratista.Id, cierre));
        contrato.EstadoEfectivo.Should().Be(EstadoContratoAcceso.Finalizado);
        contrato.FechaCierreReal.Should().Be(cierre);
        ((IAccionAuditoriaPropia)contrato).ConsumirAccionAuditoria().Should().Be(RegistroAuditoria.AccionFinalizado);
        contrato.VigenteEn(cierre).Should().Be(!suspendido, "un Activo da acceso hasta el cierre; un Suspendido no lo recupera");

        // Ya cerrado, en los dos casos: un segundo cierre responde «ya cerrado» y no registra otro hecho.
        var otraVez = await Cerrar(DespuesDelInicio, bandeja)
            .Handle(new CerrarContratoAccesoCommand(contrato.Id, cierre.AddDays(1), contrato.Version), CancellationToken.None);
        otraVez.Error.Codigo.Should().Be("ContratoAcceso.YaCerrado");
        bandeja.Registrados.Should().ContainSingle();
    }

    [Fact]
    public async Task Cerrar_registra_el_hecho_ContratoAccesoFinalizado_en_la_misma_unidad_de_trabajo_que_el_cierre()
    {
        var contrato = ContratoExistente();
        var bandeja = new BandejaSalidaFalsa(() => _unitOfWork.VecesGuardado);

        var resultado = await Cerrar(DespuesDelInicio, bandeja)
            .Handle(new CerrarContratoAccesoCommand(contrato.Id, Inicio.AddDays(5), contrato.Version), CancellationToken.None);

        resultado.EsExitoso.Should().BeTrue();
        _unitOfWork.VecesGuardado.Should().Be(1, "un solo guardado confirma el cierre y el hecho");
        var (evento, guardadosAlRegistrar) = bandeja.Registrados.Should().ContainSingle().Subject;
        guardadosAlRegistrar.Should().Be(0, "el hecho entra antes del guardado del comando, no en uno propio después");
        var finalizado = evento.Should().BeOfType<ContratoAccesoFinalizado>().Subject;
        finalizado.Should().Be(new ContratoAccesoFinalizado(contrato.Id, _centro.Id, _contratista.Id, Inicio.AddDays(5)));
        finalizado.Tipo.Should().Be("Inbound.ContratoAccesoFinalizado");
        finalizado.VersionEsquema.Should().Be(1);
        finalizado.AgregadoId.Should().Be(contrato.Id);
        finalizado.ClaveIdempotencia.Should().Be(contrato.Id.ToString("D"), "un contrato se finaliza una vez: su id es la clave");
    }

    [Fact]
    public void El_payload_de_ContratoAccesoFinalizado_lleva_solo_las_referencias_del_hecho()
    {
        var hecho = new ContratoAccesoFinalizado(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Inicio);

        using var payload = System.Text.Json.JsonDocument.Parse(System.Text.Json.JsonSerializer.Serialize(hecho, hecho.GetType()));

        payload.RootElement.EnumerateObject().Select(p => p.Name).Should().BeEquivalentTo(
            ["ContratoAccesoId", "CentroId", "EmpresaContratistaId", "FechaCierre"],
            "las columnas propias (tipo, versión, agregado, clave) no se repiten en el payload");
    }

    [Fact]
    public async Task Un_cierre_rechazado_no_registra_ningun_hecho()
    {
        // Un Pendiente de confirmar no se finaliza nunca: la transición se rechaza.
        var contrato = ContratoAcceso.Crear(_cliente.Id, _centro.Id, _contratista.Id, Inicio, null, null, pendienteDeConfirmar: true);
        _repositorio.Agregar(contrato);
        var bandeja = new BandejaSalidaFalsa();

        var resultado = await Cerrar(DespuesDelInicio, bandeja)
            .Handle(new CerrarContratoAccesoCommand(contrato.Id, Inicio.AddDays(5), contrato.Version), CancellationToken.None);

        resultado.EsExitoso.Should().BeFalse();
        bandeja.Registrados.Should().BeEmpty();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Renovar_en_otro_Tenant_preserva_la_vigencia_sin_revelar_la_version(bool versionVigente)
    {
        var contrato = TenantDeEntidad.Fijar(ContratoConFin(), Guid.NewGuid());
        var version = contrato.Version;
        var comando = new RenovarContratoAccesoCommand(contrato.Id, Inicio.AddDays(60),
            versionVigente ? version : Guid.NewGuid());

        var resultado = await Renovar(CarteraDeRenovacion()).Handle(comando, default);

        resultado.EsFallido.Should().BeTrue();
        resultado.Error.Should().Be(ContratoAccesoErrores.NoEncontrado);
        contrato.FechaFin.Should().Be(Inicio.AddDays(30));
        contrato.HistorialVigencia.Should().BeEmpty();
        contrato.Version.Should().Be(version);
        _unitOfWork.VecesGuardado.Should().Be(0);
    }

    [Fact]
    public async Task Renovar_fuera_de_alcance_falla_sin_tocarlo()
    {
        var contrato = ContratoConFin();

        var resultado = await Renovar(AlcanceSinAcceso())
            .Handle(new RenovarContratoAccesoCommand(contrato.Id, Inicio.AddDays(60), contrato.Version), CancellationToken.None);

        resultado.Error.Codigo.Should().Be("ContratoAcceso.NoEncontrado");
        contrato.FechaFin.Should().Be(Inicio.AddDays(30));
        contrato.HistorialVigencia.Should().BeEmpty();
        _unitOfWork.VecesGuardado.Should().Be(0);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Editar_fin_o_cupos_revalida_el_Centro_al_obtener_el_bloqueo(bool cambiaFin)
    {
        var contrato = ContratoConFin();
        var fin = contrato.FechaFin;
        var centros = new List<Guid> { _centro.Id };
        var cartera = new AlcanceDatosServiceFalso(false, [_cliente.Id], centroIdsVisibles: centros);
        var retirar = new RetirarCentroAlReleer(centros);
        var usuario = new CurrentUserServiceFalso(_usuario);
        var permiso = new AutorizacionInboundQuePermite();
        var tenant = new Configuracion.TenantActualFijo(_tenant);
        var tx = new TransaccionDeComandoFalsa();
        var resultado = cambiaFin
            ? await new ActualizarContratoAccesoCommandHandler(_repositorio, cartera, _unitOfWork, usuario, AntesDelInicio,
                permiso, new PoliticaNotaInternaFalsa(true), tx, retirar, ConsultasDeEdicion(), tenant)
                .Handle(new(contrato.Id, Inicio.AddDays(60), CambioNotasContrato.Fijar("Otra"), contrato.Version), default)
            : await new FijarCondicionesContratoAccesoCommandHandler(_repositorio, cartera, _unitOfWork, permiso, tx,
                retirar, ConsultasDeEdicion(), tenant, usuario, TimeProvider.System).Handle(new(contrato.Id, ConCupo, contrato.Version), default);

        centros.Should().BeEmpty();
        resultado.Error.Should().Be(ContratoAccesoErrores.NoEncontrado);
        contrato.FechaFin.Should().Be(fin);
        contrato.HistorialVigencia.Should().BeEmpty();
        contrato.CupoTrabajadores.Should().BeNull();
        _unitOfWork.VecesGuardado.Should().Be(0);
    }

    [Fact]
    public async Task Renovar_no_guarda_si_se_pierde_el_Centro_al_obtener_el_bloqueo()
    {
        var contrato = ContratoConFin();
        var centros = new List<Guid> { _centro.Id };
        var cartera = new AlcanceDatosServiceFalso(tieneAccesoTotal: false, clienteIdsVisibles: [_cliente.Id], centroIdsVisibles: centros);
        var resultado = await Renovar(cartera, invalidador: new RetirarCentroAlReleer(centros))
            .Handle(new(contrato.Id, Inicio.AddDays(60), contrato.Version), default);

        centros.Should().BeEmpty();
        resultado.Error.Should().Be(ContratoAccesoErrores.NoEncontrado);
        contrato.HistorialVigencia.Should().BeEmpty();
        _unitOfWork.VecesGuardado.Should().Be(0);
    }

    private sealed class RetirarCentroAlReleer(List<Guid> centros) : IInvalidadorAlcance
    {
        private int _lecturas;
        public void Invalidar()
        {
            if (++_lecturas == 2)
                centros.Clear();
        }
    }

    [Fact]
    public async Task Renovar_dentro_del_alcance_amplia_el_fin_lo_deja_en_el_historial_y_guarda()
    {
        var contrato = ContratoConFin();

        var resultado = await Renovar(CarteraDeRenovacion())
            .Handle(new RenovarContratoAccesoCommand(contrato.Id, Inicio.AddDays(60), contrato.Version), CancellationToken.None);

        resultado.EsExitoso.Should().BeTrue();
        contrato.FechaFin.Should().Be(Inicio.AddDays(60));
        contrato.Estado.Should().Be(EstadoContratoAcceso.Activo);
        var cambio = contrato.HistorialVigencia.Should().ContainSingle().Subject;
        cambio.Origen.Should().Be(OrigenCambioVigencia.Renovacion);
        cambio.RegistradoPorUsuarioId.Should().Be(_usuario);
        cambio.RegistradoEnUtc.Should().Be(AntesDelInicio.GetUtcNow().UtcDateTime);
        _unitOfWork.VecesGuardado.Should().Be(1);
    }

    [Fact]
    public async Task Renovar_a_un_fin_no_posterior_responde_FechaFinInvalida_sin_guardar()
    {
        var contrato = ContratoConFin();

        var resultado = await Renovar(CarteraDeRenovacion())
            .Handle(new RenovarContratoAccesoCommand(contrato.Id, Inicio.AddDays(30), contrato.Version), CancellationToken.None);

        resultado.Error.Codigo.Should().Be("ContratoAcceso.FechaFinInvalida");
        contrato.HistorialVigencia.Should().BeEmpty();
        _unitOfWork.VecesGuardado.Should().Be(0);
    }

    [Fact]
    public async Task Renovar_un_contrato_finalizado_responde_TransicionNoPermitida_sin_guardar()
    {
        var contrato = ContratoConFin();
        contrato.Finalizar(Inicio.AddDays(5));

        var resultado = await Renovar(CarteraDeRenovacion())
            .Handle(new RenovarContratoAccesoCommand(contrato.Id, Inicio.AddDays(60), contrato.Version), CancellationToken.None);

        resultado.Error.Codigo.Should().Be("ContratoAcceso.TransicionNoPermitida");
        contrato.FechaFin.Should().Be(Inicio.AddDays(30));
        _unitOfWork.VecesGuardado.Should().Be(0);
    }

    [Fact]
    public async Task Renovar_sin_usuario_no_guarda()
    {
        var contrato = ContratoConFin();

        var resultado = await new RenovarContratoAccesoCommandHandler(
                _repositorio, CarteraDeRenovacion(), _unitOfWork, new CurrentUserServiceFalso(null), AntesDelInicio,
                new AutorizacionInboundQuePermite(), new ContratosAccesoQueryContextFalso(), new Configuracion.TenantActualFijo(_tenant), new TransaccionDeComandoFalsa(),
                new InvalidadorAlcanceInerte())
            .Handle(new RenovarContratoAccesoCommand(contrato.Id, Inicio.AddDays(60), contrato.Version), CancellationToken.None);

        resultado.EsFallido.Should().BeTrue();
        contrato.FechaFin.Should().Be(Inicio.AddDays(30));
        _unitOfWork.VecesGuardado.Should().Be(0);
    }

    [Fact]
    public async Task Cancelar_fuera_de_alcance_falla_sin_tocarlo()
    {
        var contrato = ContratoExistente();

        var resultado = await Cancelar(AlcanceSinAcceso())
            .Handle(new CancelarContratoAccesoCommand(contrato.Id, contrato.Version), CancellationToken.None);

        resultado.Error.Codigo.Should().Be("ContratoAcceso.NoEncontrado");
        contrato.Estado.Should().Be(EstadoContratoAcceso.Activo);
        _unitOfWork.VecesGuardado.Should().Be(0);
    }

    [Fact]
    public async Task Cancelar_antes_del_inicio_y_sin_actividad_lo_cancela_y_guarda()
    {
        var contrato = ContratoExistente();

        var resultado = await Cancelar(AlcanceSinAcceso(_cliente.Id))
            .Handle(new CancelarContratoAccesoCommand(contrato.Id, contrato.Version), CancellationToken.None);

        resultado.EsExitoso.Should().BeTrue();
        contrato.Estado.Should().Be(EstadoContratoAcceso.Cancelado);
        contrato.EstaAbierto.Should().BeFalse();
        _unitOfWork.VecesGuardado.Should().Be(1);
    }

    [Fact]
    public async Task Cancelar_con_una_copia_de_evidencia_del_contrato_responde_TransicionNoPermitida_sin_guardar()
    {
        var contrato = ContratoExistente();
        _evidencias.Add(EvidenciaDe(Guid.NewGuid()));
        _evidencias.Add(EvidenciaDe(contrato.Id));

        var resultado = await Cancelar(AlcanceSinAcceso(_cliente.Id))
            .Handle(new CancelarContratoAccesoCommand(contrato.Id, contrato.Version), CancellationToken.None);

        resultado.Error.Codigo.Should().Be("ContratoAcceso.TransicionNoPermitida");
        contrato.Estado.Should().Be(EstadoContratoAcceso.Activo);
        _unitOfWork.VecesGuardado.Should().Be(0);
    }

    [Fact]
    public async Task Una_evidencia_de_otro_contrato_no_impide_cancelar()
    {
        var contrato = ContratoExistente();
        _evidencias.Add(EvidenciaDe(Guid.NewGuid()));

        (await Cancelar(AlcanceSinAcceso(_cliente.Id))
            .Handle(new CancelarContratoAccesoCommand(contrato.Id, contrato.Version), CancellationToken.None)).EsExitoso.Should().BeTrue();
        contrato.Estado.Should().Be(EstadoContratoAcceso.Cancelado);
    }

    [Fact]
    public async Task Cancelar_el_dia_de_inicio_responde_TransicionNoPermitida_sin_guardar()
    {
        var contrato = ContratoExistente();
        var elDiaDeInicio = new RelojFijo(new DateTimeOffset(2026, 3, 1, 9, 0, 0, TimeSpan.Zero));

        var resultado = await Cancelar(AlcanceSinAcceso(_cliente.Id), elDiaDeInicio)
            .Handle(new CancelarContratoAccesoCommand(contrato.Id, contrato.Version), CancellationToken.None);

        resultado.Error.Codigo.Should().Be("ContratoAcceso.TransicionNoPermitida");
        contrato.Estado.Should().Be(EstadoContratoAcceso.Activo);
        _unitOfWork.VecesGuardado.Should().Be(0);
    }

    [Fact]
    public async Task Cancelar_a_las_23_30_UTC_del_dia_anterior_al_inicio_ya_es_el_dia_de_inicio_en_Madrid()
    {
        var contrato = ContratoExistente();
        var horaYMediaAntes = new RelojFijo(new DateTimeOffset(2026, 2, 28, 22, 30, 0, TimeSpan.Zero));
        var mediaHoraAntes = new RelojFijo(new DateTimeOffset(2026, 2, 28, 23, 30, 0, TimeSpan.Zero));

        var resultado = await Cancelar(AlcanceSinAcceso(_cliente.Id), mediaHoraAntes)
            .Handle(new CancelarContratoAccesoCommand(contrato.Id, contrato.Version), CancellationToken.None);

        resultado.Error.Codigo.Should().Be("ContratoAcceso.TransicionNoPermitida",
            "a las 23:30 UTC del 28 de febrero son las 00:30 del 1 de marzo en Europe/Madrid: el contrato ya empezó");
        contrato.Estado.Should().Be(EstadoContratoAcceso.Activo);
        _unitOfWork.VecesGuardado.Should().Be(0);

        // Control positivo: una hora antes todavía es el 28 en Madrid y Cancelar cabe.
        (await Cancelar(AlcanceSinAcceso(_cliente.Id), horaYMediaAntes)
            .Handle(new CancelarContratoAccesoCommand(contrato.Id, contrato.Version), CancellationToken.None)).EsExitoso.Should().BeTrue();
        contrato.Estado.Should().Be(EstadoContratoAcceso.Cancelado);
    }

    [Fact]
    public async Task Cerrar_un_contrato_cancelado_responde_TransicionNoPermitida_y_no_YaCerrado()
    {
        var contrato = ContratoExistente();
        contrato.Cancelar(Inicio.AddDays(-1), tieneActividad: false);

        var resultado = await Cerrar(DespuesDelInicio, new BandejaSalidaFalsa())
            .Handle(new CerrarContratoAccesoCommand(contrato.Id, Inicio.AddDays(5), contrato.Version), CancellationToken.None);

        resultado.Error.Codigo.Should().Be("ContratoAcceso.TransicionNoPermitida", "un Cancelado no se cerró nunca");
        contrato.Estado.Should().Be(EstadoContratoAcceso.Cancelado);
        contrato.FechaCierreReal.Should().BeNull();
        _unitOfWork.VecesGuardado.Should().Be(0);
    }

    [Fact]
    public async Task Cerrar_un_cancelado_al_que_la_version_anterior_escribio_cierre_sigue_siendo_TransicionNoPermitida()
    {
        var contrato = ContratoExistente();
        contrato.Cancelar(Inicio.AddDays(-1), tieneActividad: false);
        typeof(ContratoAcceso).GetProperty(nameof(ContratoAcceso.FechaCierreReal))!.SetValue(contrato, Inicio.AddDays(5));

        var resultado = await Cerrar(DespuesDelInicio, new BandejaSalidaFalsa())
            .Handle(new CerrarContratoAccesoCommand(contrato.Id, Inicio.AddDays(6), contrato.Version), CancellationToken.None);

        resultado.Error.Codigo.Should().Be("ContratoAcceso.TransicionNoPermitida", "un Cancelado no se finalizó nunca");
        contrato.EstadoEfectivo.Should().Be(EstadoContratoAcceso.Cancelado);
        contrato.VigenteEn(Inicio).Should().BeFalse();
        _unitOfWork.VecesGuardado.Should().Be(0);
    }

    [Fact]
    public void El_validador_mide_el_motivo_recortado_como_el_dominio()
    {
        var limite = new string('m', CondicionesContratoAcceso.LongitudMaximaMotivoCupo);
        var validador = new CondicionesContratoAccesoDatosValidator();

        var conRelleno = new CondicionesContratoAccesoDatos(CupoTrabajadores: 1, MotivoCupo: $"  {limite}  ");
        validador.Validate(conRelleno).IsValid.Should().BeTrue("recortado cabe en el límite");
        conRelleno.ADominio().EsExitoso.Should().BeTrue();

        var largo = new CondicionesContratoAccesoDatos(CupoTrabajadores: 1, MotivoCupo: limite + "m");
        validador.Validate(largo).IsValid.Should().BeFalse();
        largo.ADominio().EsExitoso.Should().BeFalse();
    }

    [Fact]
    public async Task Cerrar_un_contrato_que_cerro_la_version_anterior_responde_YaCerrado_y_lo_muestra_Finalizado()
    {
        var contrato = ContratoConFin();
        typeof(ContratoAcceso).GetProperty(nameof(ContratoAcceso.FechaCierreReal))!.SetValue(contrato, Inicio.AddDays(5));

        var resultado = await Cerrar(DespuesDelInicio, new BandejaSalidaFalsa())
            .Handle(new CerrarContratoAccesoCommand(contrato.Id, Inicio.AddDays(6), contrato.Version), CancellationToken.None);

        resultado.Error.Codigo.Should().Be("ContratoAcceso.YaCerrado");
        contrato.FechaCierreReal.Should().Be(Inicio.AddDays(5));
        ContratoAccesoDto.Desde(contrato, Inicio, conNotaInterna: false).Estado.Should().Be(EstadoContratoAcceso.Finalizado);

        (await Renovar(CarteraDeRenovacion())
            .Handle(new RenovarContratoAccesoCommand(contrato.Id, Inicio.AddDays(60), contrato.Version), CancellationToken.None))
            .Error.Codigo.Should().Be("ContratoAcceso.TransicionNoPermitida", "un Finalizado no se renueva");
        contrato.FechaFin.Should().Be(Inicio.AddDays(30));
        _unitOfWork.VecesGuardado.Should().Be(0);
    }

    [Fact]
    public async Task Actualizar_solo_las_notas_no_necesita_usuario()
    {
        var contrato = ContratoExistente();

        var resultado = await new ActualizarContratoAccesoCommandHandler(
                _repositorio, CarteraDeRenovacion(), _unitOfWork, new CurrentUserServiceFalso(null), AntesDelInicio, new AutorizacionInboundQuePermite(),
                new PoliticaNotaInternaFalsa(true), new TransaccionDeComandoFalsa(),
                new InvalidadorAlcanceInerte(), ConsultasDeEdicion(), new Configuracion.TenantActualFijo(_tenant))
            .Handle(new ActualizarContratoAccesoCommand(contrato.Id, null, CambioNotasContrato.Fijar("Solo la nota"), contrato.Version), CancellationToken.None);

        resultado.EsExitoso.Should().BeTrue();
        contrato.Notas.Should().Be("Solo la nota");
        contrato.HistorialVigencia.Should().BeEmpty();
        _unitOfWork.VecesGuardado.Should().Be(1);
    }

    [Fact]
    public async Task Actualizar_el_fin_de_un_contrato_suspendido_responde_TransicionNoPermitida_sin_guardar()
    {
        var contrato = ContratoConFin();
        contrato.Suspender();

        var resultado = await Actualizar(CarteraDeRenovacion())
            .Handle(new ActualizarContratoAccesoCommand(contrato.Id, Inicio.AddDays(90), CambioNotasContrato.Fijar("Nota"), contrato.Version), CancellationToken.None);

        resultado.Error.Codigo.Should().Be("ContratoAcceso.TransicionNoPermitida", "la vía para ampliar el fin de un Suspendido es Renovar");
        contrato.FechaFin.Should().Be(Inicio.AddDays(30));
        contrato.HistorialVigencia.Should().BeEmpty();
        _unitOfWork.VecesGuardado.Should().Be(0);
    }

    [Fact]
    public async Task FijarCondiciones_en_un_contrato_finalizado_responde_TransicionNoPermitida_sin_guardar()
    {
        var contrato = ContratoExistente();
        contrato.Finalizar(Inicio.AddDays(5));

        var resultado = await FijarCondiciones(CarteraDeRenovacion())
            .Handle(new FijarCondicionesContratoAccesoCommand(contrato.Id, ConCupo, contrato.Version), CancellationToken.None);

        resultado.Error.Codigo.Should().Be("ContratoAcceso.TransicionNoPermitida");
        contrato.Condiciones.Should().Be(CondicionesContratoAcceso.SinFijar);
        _unitOfWork.VecesGuardado.Should().Be(0);
    }

    [Fact]
    public void Un_motivo_en_blanco_sin_cupo_lo_aceptan_el_validador_y_el_dominio_como_ausente()
    {
        var datos = new CondicionesContratoAccesoDatos(MotivoCupo: "   ");

        new CondicionesContratoAccesoDatosValidator().Validate(datos).IsValid.Should().BeTrue();
        var condiciones = datos.ADominio();
        condiciones.EsExitoso.Should().BeTrue();
        condiciones.Valor.MotivoCupo.Should().BeNull();

        // Y con cupo, un motivo en blanco no vale en ninguno de los dos.
        var conCupo = new CondicionesContratoAccesoDatos(CupoTrabajadores: 3, MotivoCupo: "   ");
        new CondicionesContratoAccesoDatosValidator().Validate(conCupo).IsValid.Should().BeFalse();
        conCupo.ADominio().EsExitoso.Should().BeFalse();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task FijarCondiciones_en_otro_Tenant_preserva_los_cupos_sin_revelar_la_version(bool versionVigente)
    {
        var contrato = TenantDeEntidad.Fijar(ContratoExistente(), Guid.NewGuid());
        var version = contrato.Version;
        var comando = new FijarCondicionesContratoAccesoCommand(contrato.Id, ConCupo,
            versionVigente ? version : Guid.NewGuid());

        var resultado = await FijarCondiciones(CarteraDeRenovacion()).Handle(comando, default);

        resultado.EsFallido.Should().BeTrue();
        resultado.Error.Should().Be(ContratoAccesoErrores.NoEncontrado);
        contrato.Condiciones.Should().Be(CondicionesContratoAcceso.SinFijar);
        contrato.Version.Should().Be(version);
        _unitOfWork.VecesGuardado.Should().Be(0);
    }

    [Fact]
    public async Task FijarCondiciones_fuera_de_alcance_falla_sin_tocarlo()
    {
        var contrato = ContratoExistente();

        var resultado = await FijarCondiciones(AlcanceSinAcceso())
            .Handle(new FijarCondicionesContratoAccesoCommand(contrato.Id, ConCupo, contrato.Version), CancellationToken.None);

        resultado.Error.Codigo.Should().Be("ContratoAcceso.NoEncontrado");
        contrato.Condiciones.Should().Be(CondicionesContratoAcceso.SinFijar);
        _unitOfWork.VecesGuardado.Should().Be(0);
    }

    [Fact]
    public async Task El_alta_admite_la_duda_pero_un_contrato_activo_no_puede_adoptarla()
    {
        var duda = ConCupo with { PropiaActividad = PropiaActividadContrato.NoLoSe };
        var alta = new CrearContratoAccesoCommand(_cliente.Id, _centro.Id, _contratista.Id, Inicio, null, null,
            duda, ContactoNombre, ContactoCorreo);
        (await Crear(AlcanceSinAcceso(_cliente.Id)).Handle(alta, default)).EsExitoso.Should().BeTrue();
        var pendiente = _repositorio.Contratos.Should().ContainSingle().Which;
        pendiente.PropiaActividad.Should().Be(PropiaActividadContrato.NoLoSe);
        pendiente.Estado.Should().Be(EstadoContratoAcceso.PendienteDeConfirmar);
        var activo = ContratoExistente();
        var resultado = await FijarCondiciones(CarteraDeRenovacion()).Handle(
            new FijarCondicionesContratoAccesoCommand(activo.Id, duda, activo.Version), default);
        resultado.Error.Codigo.Should().Be("ContratoAcceso.TransicionNoPermitida");
        activo.PropiaActividad.Should().NotBe(PropiaActividadContrato.NoLoSe);
        _unitOfWork.VecesGuardado.Should().Be(1);
    }

    [Fact]
    public async Task FijarCondiciones_dentro_del_alcance_las_guarda()
    {
        var contrato = ContratoExistente();

        var resultado = await FijarCondiciones(CarteraDeRenovacion())
            .Handle(new FijarCondicionesContratoAccesoCommand(contrato.Id, ConCupo, contrato.Version), CancellationToken.None);

        resultado.EsExitoso.Should().BeTrue();
        contrato.Tipo.Should().Be(TipoContratoAcceso.Temporal);
        contrato.PropiaActividad.Should().Be(PropiaActividadContrato.No);
        contrato.NivelMaxSubcontrata.Should().Be(1);
        contrato.CupoTrabajadores.Should().Be(8);
        contrato.CupoSubcontratas.Should().Be(2);
        contrato.MotivoCupo.Should().Be("Aforo del muelle");
        _unitOfWork.VecesGuardado.Should().Be(1);
    }

    [Fact]
    public async Task FijarCondiciones_identicas_responde_SinCambios_sin_guardar_ni_pedir_auditoria()
    {
        // Un éxito sin cambio no dejaría fila de auditoría: EF no actualiza la fila y el interceptor consume la marca.
        var contrato = ContratoExistente();
        var manejador = FijarCondiciones(CarteraDeRenovacion());
        (await manejador.Handle(new FijarCondicionesContratoAccesoCommand(contrato.Id, ConCupo, contrato.Version), CancellationToken.None))
            .EsExitoso.Should().BeTrue();
        ((IAccionAuditoriaPropia)contrato).ConsumirAccionAuditoria();

        var resultado = await manejador.Handle(
            new FijarCondicionesContratoAccesoCommand(contrato.Id, ConCupo, contrato.Version), CancellationToken.None);

        resultado.Error.Codigo.Should().Be("ContratoAcceso.SinCambios");
        ((IAccionAuditoriaPropia)contrato).ConsumirAccionAuditoria().Should().BeNull();
        _unitOfWork.VecesGuardado.Should().Be(1, "solo guardó la primera, que sí cambiaba");
    }

    [Fact]
    public async Task FijarCondiciones_con_cupo_sin_motivo_responde_CondicionesInvalidas_sin_guardar()
    {
        var contrato = ContratoExistente();
        var comando = new FijarCondicionesContratoAccesoCommand(contrato.Id, new CondicionesContratoAccesoDatos(CupoTrabajadores: 4), contrato.Version);

        new FijarCondicionesContratoAccesoCommandValidator().Validate(comando).IsValid.Should().BeFalse();
        var resultado = await FijarCondiciones(CarteraDeRenovacion()).Handle(comando, CancellationToken.None);

        resultado.Error.Codigo.Should().Be("ContratoAcceso.CondicionesInvalidas");
        contrato.CupoTrabajadores.Should().BeNull();
        _unitOfWork.VecesGuardado.Should().Be(0);
    }

    [Theory]
    [InlineData(-1, null, null, null)]
    [InlineData(6, null, null, null)]
    [InlineData(null, -1, null, "x")]
    [InlineData(null, null, -1, "x")]
    [InlineData(null, null, null, "Sin cupo")]
    public void El_validador_de_condiciones_rechaza_lo_que_el_dominio_rechaza(int? nivel, int? trabajadores, int? subcontratas, string? motivo)
    {
        var datos = new CondicionesContratoAccesoDatos(null, null, nivel, trabajadores, subcontratas, motivo);

        new CondicionesContratoAccesoDatosValidator().Validate(datos).IsValid.Should().BeFalse();
        datos.ADominio().EsExitoso.Should().BeFalse();
    }

    // DECISION_LOG 3585: hasta 5 niveles. El validador y el dominio dicen lo mismo que el CHECK.
    [Theory]
    [InlineData(4)]
    [InlineData(5)]
    public void El_validador_de_condiciones_acepta_un_nivel_de_4_o_5(int nivel)
    {
        var datos = new CondicionesContratoAccesoDatos(NivelMaxSubcontrata: nivel);

        new CondicionesContratoAccesoDatosValidator().Validate(datos).IsValid.Should().BeTrue();
        datos.ADominio().EsExitoso.Should().BeTrue();
    }

    [Fact]
    public async Task Crear_con_condiciones_las_guarda_y_con_condiciones_invalidas_no_guarda()
    {
        var conCondiciones = await Crear(AlcanceSinAcceso(_cliente.Id)).Handle(
            new CrearContratoAccesoCommand(_cliente.Id, _centro.Id, _contratista.Id, Inicio, null, null, ConCupo, ContactoNombre, ContactoCorreo), CancellationToken.None);

        conCondiciones.EsExitoso.Should().BeTrue();
        _repositorio.Contratos.Should().ContainSingle().Which.CupoTrabajadores.Should().Be(8);

        var invalidas = await Crear(AlcanceSinAcceso(_cliente.Id)).Handle(
            new CrearContratoAccesoCommand(_cliente.Id, _centro.Id, _contratista.Id, Inicio, null, null,
                new CondicionesContratoAccesoDatos(NivelMaxSubcontrata: 9)), CancellationToken.None);

        invalidas.Error.Codigo.Should().Be("ContratoAcceso.CondicionesInvalidas");
        _repositorio.Contratos.Should().ContainSingle();
        _unitOfWork.VecesGuardado.Should().Be(1);
    }

    [Fact]
    public async Task Eliminar_fuera_de_alcance_falla_sin_tocarlo()
    {
        var contrato = ContratoExistente();

        var resultado = await Eliminar(AlcanceSinAcceso())
            .Handle(new EliminarContratoAccesoCommand(contrato.Id, contrato.Version), CancellationToken.None);

        resultado.Error.Codigo.Should().Be("ContratoAcceso.NoEncontrado");
        contrato.EstaEliminado.Should().BeFalse();
        _unitOfWork.VecesGuardado.Should().Be(0);
    }

    // DN1 (DECISION_LOG 2026-11-15): solo se elimina un contrato Cancelado o que no ha empezado. El reloj de estas pruebas
    // marca dos días antes del inicio (1 de marzo) salvo donde se dice.

    [Fact]
    public async Task Eliminar_un_contrato_que_no_ha_empezado_lo_elimina_con_su_usuario_y_guarda()
    {
        var contrato = ContratoExistente();

        var resultado = await Eliminar(AlcanceSinAcceso(_cliente.Id))
            .Handle(new EliminarContratoAccesoCommand(contrato.Id, contrato.Version), CancellationToken.None);

        resultado.EsExitoso.Should().BeTrue();
        contrato.EstaEliminado.Should().BeTrue();
        contrato.EliminadoPorUsuarioId.Should().Be(_usuario);
        _unitOfWork.VecesGuardado.Should().Be(1);
    }

    [Fact]
    public async Task Eliminar_con_una_version_obsoleta_responde_el_conflicto_sin_eliminar_ni_guardar()
    {
        // El contrato aún no ha empezado: sin la Version, DN1 dejaría eliminarlo; solo la versión obsoleta lo impide.
        var contrato = ContratoExistente();

        var resultado = await Eliminar(AlcanceSinAcceso(_cliente.Id))
            .Handle(new EliminarContratoAccesoCommand(contrato.Id, Guid.NewGuid()), CancellationToken.None);

        resultado.Error.Codigo.Should().Be(ConcurrenciaOptimista.CodigoConflicto);
        contrato.EstaEliminado.Should().BeFalse();
        _unitOfWork.VecesGuardado.Should().Be(0);
    }

    [Fact]
    public async Task Eliminar_un_contrato_que_ya_empezo_y_no_esta_cancelado_responde_TransicionNoPermitida_sin_guardar()
    {
        var contrato = ContratoExistente();
        var elDiaDeInicio = new RelojFijo(new DateTimeOffset(2026, 3, 1, 9, 0, 0, TimeSpan.Zero));

        var resultado = await Eliminar(AlcanceSinAcceso(_cliente.Id), elDiaDeInicio)
            .Handle(new EliminarContratoAccesoCommand(contrato.Id, contrato.Version), CancellationToken.None);

        resultado.Error.Codigo.Should().Be("ContratoAcceso.TransicionNoPermitida");
        contrato.EstaEliminado.Should().BeFalse();
        _unitOfWork.VecesGuardado.Should().Be(0);
    }

    [Fact]
    public async Task Eliminar_un_contrato_finalizado_responde_TransicionNoPermitida_sin_guardar()
    {
        var contrato = ContratoExistente();
        contrato.Finalizar(Inicio.AddDays(5));
        var despuesDelCierre = new RelojFijo(new DateTimeOffset(2026, 3, 20, 9, 0, 0, TimeSpan.Zero));

        var resultado = await Eliminar(AlcanceSinAcceso(_cliente.Id), despuesDelCierre)
            .Handle(new EliminarContratoAccesoCommand(contrato.Id, contrato.Version), CancellationToken.None);

        resultado.Error.Codigo.Should().Be("ContratoAcceso.TransicionNoPermitida");
        contrato.EstaEliminado.Should().BeFalse();
        _unitOfWork.VecesGuardado.Should().Be(0);
    }

    [Fact]
    public async Task Eliminar_a_las_23_30_UTC_del_dia_anterior_al_inicio_ya_es_el_dia_de_inicio_en_Madrid()
    {
        var contrato = ContratoExistente();
        var horaYMediaAntes = new RelojFijo(new DateTimeOffset(2026, 2, 28, 22, 30, 0, TimeSpan.Zero));
        var mediaHoraAntes = new RelojFijo(new DateTimeOffset(2026, 2, 28, 23, 30, 0, TimeSpan.Zero));

        var resultado = await Eliminar(AlcanceSinAcceso(_cliente.Id), mediaHoraAntes)
            .Handle(new EliminarContratoAccesoCommand(contrato.Id, contrato.Version), CancellationToken.None);

        resultado.Error.Codigo.Should().Be("ContratoAcceso.TransicionNoPermitida",
            "a las 23:30 UTC del 28 de febrero son las 00:30 del 1 de marzo en Europe/Madrid: el contrato ya empezó");
        contrato.EstaEliminado.Should().BeFalse();
        _unitOfWork.VecesGuardado.Should().Be(0);

        // Control positivo: una hora antes todavía es el 28 en Madrid y Eliminar cabe.
        (await Eliminar(AlcanceSinAcceso(_cliente.Id), horaYMediaAntes)
            .Handle(new EliminarContratoAccesoCommand(contrato.Id, contrato.Version), CancellationToken.None)).EsExitoso.Should().BeTrue();
        contrato.EstaEliminado.Should().BeTrue();
    }

    [Fact]
    public async Task Eliminar_un_contrato_cancelado_lo_elimina_aunque_ya_pasara_su_fecha_de_inicio()
    {
        var contrato = ContratoExistente();
        contrato.Cancelar(Inicio.AddDays(-1), tieneActividad: false);
        var despuesDelInicio = new RelojFijo(new DateTimeOffset(2026, 3, 20, 9, 0, 0, TimeSpan.Zero));

        var resultado = await Eliminar(AlcanceSinAcceso(_cliente.Id), despuesDelInicio)
            .Handle(new EliminarContratoAccesoCommand(contrato.Id, contrato.Version), CancellationToken.None);

        resultado.EsExitoso.Should().BeTrue();
        contrato.EstaEliminado.Should().BeTrue();
        _unitOfWork.VecesGuardado.Should().Be(1);
    }

    [Fact]
    public async Task Cerrar_dentro_del_alcance_lo_finaliza_y_cerrarlo_otra_vez_responde_YaCerrado()
    {
        var contrato = ContratoExistente();
        var alcance = new AlcanceDatosServiceFalso(false, [_cliente.Id], centroIdsVisibles: [_centro.Id]);

        (await Cerrar(DespuesDelInicio, new BandejaSalidaFalsa(), alcance)
            .Handle(new CerrarContratoAccesoCommand(contrato.Id, Inicio.AddDays(5), contrato.Version), CancellationToken.None)).EsExitoso.Should().BeTrue();
        contrato.FechaCierreReal.Should().Be(Inicio.AddDays(5));
        contrato.Estado.Should().Be(EstadoContratoAcceso.Finalizado, "Cerrar es Finalizar: D-21 retira Reabrir");

        (await Cerrar(DespuesDelInicio, new BandejaSalidaFalsa(), alcance)
            .Handle(new CerrarContratoAccesoCommand(contrato.Id, Inicio.AddDays(6), contrato.Version), CancellationToken.None))
            .Error.Codigo.Should().Be("ContratoAcceso.YaCerrado");
        _unitOfWork.VecesGuardado.Should().Be(1);
    }

    private ContratoAcceso ContratoConFin()
    {
        var contrato = ContratoAcceso.Crear(_cliente.Id, _centro.Id, _contratista.Id, Inicio, Inicio.AddDays(30), "Nota");
        TenantDeEntidad.Fijar(contrato, _tenant);
        _repositorio.Agregar(contrato);
        return contrato;
    }

    private static EvidenciaInbound EvidenciaDe(Guid contratoAccesoId) =>
        EvidenciaInbound.Registrar(
            new EvidenciaInbound.Procedencia(contratoAccesoId, Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid()), Guid.NewGuid(),
            new EvidenciaInbound.Sujeto(Guid.NewGuid(), "Ana Pérez", "12345678Z"), Inicio, Inicio.AddYears(1),
            soloConclusionAptitud: false, conclusion: null,
            new EvidenciaInbound.ArchivoCopiado($"{Guid.NewGuid():N}/copia.pdf", new string('a', 64)), Guid.NewGuid(), DateTime.UtcNow);

    private sealed class EvidenciasFalsas(List<EvidenciaInbound> evidencias) : IEvidenciasInboundQueryContext
    {
        public IQueryable<EvidenciaInbound> EvidenciasInbound => new TestAsyncQueryable<EvidenciaInbound>(evidencias.AsQueryable());
    }

    private sealed class RelojFijo(DateTimeOffset ahora) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => ahora;
    }

    // ── Lecturas ─────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task Solo_la_ficha_visible_que_pide_Actividades_recibe_sus_periodos_y_versiones_sin_las_notas()
    {
        var contrato = ContratoAcceso.Crear(_cliente.Id, _centro.Id, _contratista.Id, Inicio, null, "Nota");
        var contexto = new ContratosAccesoQueryContextFalso();
        contexto.ListaContratos.Add(contrato);
        var usuario = Guid.NewGuid();
        var actividad = new ActividadCatalogo("montaje", "Montaje");
        var anterior = ActividadContrato.Anadir(contrato.Id, actividad, usuario);
        var ahora = new DateTime(2026, 3, 5, 10, 0, 0, DateTimeKind.Utc);
        anterior.Cerrar(contrato, Inicio.AddDays(4), "Terminada", usuario, ahora);
        var prevista = ActividadContrato.Anadir(contrato, actividad, usuario, Inicio.AddDays(7), Inicio);
        prevista.Anular(contrato, "Error de alta", usuario, ahora);
        contexto.ListaActividades.AddRange([prevista, ActividadContrato.Anadir(Guid.NewGuid(), actividad, usuario), anterior]);

        var consulta = new ObtenerContratoAccesoPorIdQuery(contrato.Id) { IncluirActividades = true };
        var fuera = new ObtenerContratoAccesoPorIdQueryHandler(contexto, AlcanceSinAcceso(_otroCliente.Id),
            new PoliticaNotaInternaFalsa(false), new AutorizacionInboundQuePermite());
        (await fuera.Handle(consulta, CancellationToken.None)).Should().BeNull();

        var dentro = new ObtenerContratoAccesoPorIdQueryHandler(contexto, AlcanceSinAcceso(_cliente.Id),
            new PoliticaNotaInternaFalsa(false), new AutorizacionInboundQuePermite());
        var sinActividades = await dentro.Handle(new ObtenerContratoAccesoPorIdQuery(contrato.Id), CancellationToken.None);
        sinActividades!.Actividades.Should().BeNull();
        var ficha = await dentro.Handle(consulta, CancellationToken.None);
        ficha!.Notas.Should().BeNull();
        ficha.Actividades.Should().Equal(
            new ActividadContratoDto(anterior.Id, actividad.Id, Inicio, Inicio.AddDays(4), false, anterior.Version),
            new ActividadContratoDto(prevista.Id, actividad.Id, Inicio.AddDays(7), null, true, prevista.Version));
    }

    [Fact]
    public async Task ObtenerPorId_fuera_de_alcance_responde_null_y_dentro_devuelve_el_contrato()
    {
        var contrato = ContratoAcceso.Crear(_cliente.Id, _centro.Id, _contratista.Id, Inicio, null, "Nota");
        var contexto = new ContratosAccesoQueryContextFalso();
        contexto.ListaContratos.Add(contrato);

        (await new ObtenerContratoAccesoPorIdQueryHandler(contexto, AlcanceSinAcceso(_otroCliente.Id), new PoliticaNotaInternaFalsa(true), new AutorizacionInboundQuePermite())
            .Handle(new ObtenerContratoAccesoPorIdQuery(contrato.Id), CancellationToken.None)).Should().BeNull();

        var visible = await new ObtenerContratoAccesoPorIdQueryHandler(contexto, AlcanceSinAcceso(_cliente.Id), new PoliticaNotaInternaFalsa(true), new AutorizacionInboundQuePermite())
            .Handle(new ObtenerContratoAccesoPorIdQuery(contrato.Id), CancellationToken.None);
        visible!.Id.Should().Be(contrato.Id);
        visible.Notas.Should().Be("Nota");
        visible.NotasVisibles.Should().BeTrue();

        var sinNota = await new ObtenerContratoAccesoPorIdQueryHandler(contexto, AlcanceSinAcceso(_cliente.Id), new PoliticaNotaInternaFalsa(false), new AutorizacionInboundQuePermite())
            .Handle(new ObtenerContratoAccesoPorIdQuery(contrato.Id), CancellationToken.None);
        sinNota!.Notas.Should().BeNull("las notas siguen la política de la «Nota interna»");
        sinNota.NotasVisibles.Should().BeFalse();
    }

    [Fact]
    public async Task El_listado_se_acota_al_alcance_y_filtra_por_Centro_Empresa_contratista_y_vigencia()
    {
        var otraContratista = Guid.NewGuid();
        var vigente = ContratoAcceso.Crear(_cliente.Id, _centro.Id, _contratista.Id, Inicio, Inicio.AddDays(30), null);
        var caducado = ContratoAcceso.Crear(_cliente.Id, _centro.Id, _contratista.Id, Inicio.AddDays(-60), Inicio.AddDays(-1), null);
        var deOtraContratista = ContratoAcceso.Crear(_cliente.Id, _centro.Id, otraContratista, Inicio, null, null);
        var fueraDeAlcance = ContratoAcceso.Crear(_otroCliente.Id, _centroDeOtroCliente.Id, _contratista.Id, Inicio, null, null);
        var eliminado = ContratoAcceso.Crear(_cliente.Id, _centro.Id, _contratista.Id, Inicio, null, null);
        eliminado.MarcarComoEliminado(Guid.NewGuid());
        var contexto = new ContratosAccesoQueryContextFalso();
        contexto.ListaContratos.AddRange([vigente, caducado, deOtraContratista, fueraDeAlcance, eliminado]);
        var handler = new ObtenerContratosAccesoQueryHandler(contexto, AlcanceSinAcceso(_cliente.Id), new PoliticaNotaInternaFalsa(true), new AutorizacionInboundQuePermite(),
            ContarAsignacionesPendientesQueryTests.RecuentoParaPruebas());

        (await handler.Handle(new ObtenerContratosAccesoQuery(), CancellationToken.None))
            .Select(c => c.Id).Should().BeEquivalentTo([vigente.Id, caducado.Id, deOtraContratista.Id]);
        (await handler.Handle(new ObtenerContratosAccesoQuery(EmpresaContratistaId: _contratista.Id), CancellationToken.None))
            .Select(c => c.Id).Should().BeEquivalentTo([vigente.Id, caducado.Id]);
        (await handler.Handle(new ObtenerContratosAccesoQuery(CentroId: _centroDeOtroCliente.Id), CancellationToken.None))
            .Should().BeEmpty("el Centro de un Cliente empresarial fuera de alcance no abre sus contratos");
        (await handler.Handle(new ObtenerContratosAccesoQuery(_centro.Id, _contratista.Id, Inicio), CancellationToken.None))
            .Select(c => c.Id).Should().Equal([vigente.Id]);
    }

    [Fact]
    public async Task El_filtro_de_vencimiento_respeta_los_bordes_del_dia_de_negocio_y_admite_otro_plazo()
    {
        // En Madrid ya es 7 de marzo, aunque el reloj UTC siga en el día 6.
        using var reloj = DiaDeNegocio.FijarRelojEnEsteFlujo(new RelojFijo(new DateTimeOffset(2026, 3, 6, 23, 30, 0, TimeSpan.Zero)));
        var hoy = new DateOnly(2026, 3, 7);
        var contexto = new ContratosAccesoQueryContextFalso();
        var contratos = new[] { -1, 0, 30, 31 }
            .Select(dias => ContratoAcceso.Crear(_cliente.Id, _centro.Id, _contratista.Id, Inicio, hoy.AddDays(dias), null))
            .ToArray();
        contexto.ListaContratos.AddRange(contratos);
        var handler = new ObtenerContratosAccesoQueryHandler(contexto, AlcanceSinAcceso(_cliente.Id), new PoliticaNotaInternaFalsa(true), new AutorizacionInboundQuePermite(),
            ContarAsignacionesPendientesQueryTests.RecuentoParaPruebas());
        var consulta = new ObtenerContratosAccesoQuery(SoloProximosAVencer: true);

        (await handler.Handle(consulta, CancellationToken.None)).Select(c => c.FechaFin)
            .Should().BeEquivalentTo(new DateOnly?[] { hoy, hoy.AddDays(30) });
        (await handler.Handle(consulta with { DiasParaVencer = 31 }, CancellationToken.None)).Select(c => c.FechaFin)
            .Should().BeEquivalentTo(new DateOnly?[] { hoy, hoy.AddDays(30), hoy.AddDays(31) });
        (await handler.Handle(consulta with { DiasParaVencer = 0 }, CancellationToken.None)).Select(c => c.FechaFin)
            .Should().Equal(hoy);
        (await handler.Handle(consulta with { DiasParaVencer = -1 }, CancellationToken.None)).Should().BeEmpty();
    }

    [Fact]
    public async Task El_filtro_de_vencimiento_reproduce_el_filtro_web_y_respeta_la_cartera_por_Cliente_empresarial()
    {
        using var reloj = DiaDeNegocio.FijarRelojEnEsteFlujo(DespuesDelInicio);
        var hoy = Inicio.AddDays(5);
        var fin = hoy.AddDays(10);
        ContratoAcceso Crear(DateOnly? fechaFin, bool pendiente = false) =>
            ContratoAcceso.Crear(_cliente.Id, _centro.Id, _contratista.Id, Inicio, fechaFin, null, pendienteDeConfirmar: pendiente);

        var activo = Crear(hoy);
        var suspendido = Crear(hoy.AddDays(30));
        suspendido.Suspender();
        var vencido = Crear(hoy.AddDays(-1));
        var suspendidoVencido = Crear(hoy.AddDays(-1));
        suspendidoVencido.Suspender();
        var finalizado = Crear(fin);
        finalizado.Finalizar(hoy);
        var suspendidoFinalizado = Crear(fin);
        suspendidoFinalizado.Suspender();
        suspendidoFinalizado.Finalizar(hoy, hoy);
        var cancelado = ContratoAcceso.Crear(_cliente.Id, _centro.Id, _contratista.Id, hoy.AddDays(1), fin, null);
        cancelado.Cancelar(hoy, tieneActividad: false);
        var rechazado = Crear(fin, pendiente: true);
        rechazado.RechazarPorTenantContratista();
        var fueraDeCartera = ContratoAcceso.Crear(_otroCliente.Id, _centroDeOtroCliente.Id, _contratista.Id, Inicio, fin, null);
        var contexto = new ContratosAccesoQueryContextFalso();
        contexto.ListaContratos.AddRange([activo, suspendido, finalizado, suspendidoFinalizado, cancelado, rechazado,
            Crear(null), Crear(fin, pendiente: true), vencido, suspendidoVencido, Crear(hoy.AddDays(31)), fueraDeCartera]);
        var handler = new ObtenerContratosAccesoQueryHandler(contexto, AlcanceSinAcceso(_cliente.Id), new PoliticaNotaInternaFalsa(true), new AutorizacionInboundQuePermite(),
            ContarAsignacionesPendientesQueryTests.RecuentoParaPruebas());

        var listado = await handler.Handle(new ObtenerContratosAccesoQuery(), CancellationToken.None);
        listado.Take(2).Select(c => c.Id).Should().BeEquivalentTo([vencido.Id, suspendidoVencido.Id]);
        listado.Where(c => c.VencidoSinCierre).Select(c => c.Id).Should().BeEquivalentTo([vencido.Id, suspendidoVencido.Id]);
        var vencidos = await handler.Handle(new ObtenerContratosAccesoQuery { SoloVencidosSinCierre = true }, default);
        vencidos.Select(c => c.Id).Should().Equal(listado.Take(2).Select(c => c.Id));
        vencidos.Single(c => c.Id == suspendidoVencido.Id).Estado.Should().Be(EstadoContratoAcceso.Suspendido);
        var previstosPorLaWeb = listado.Where(c => c.Estado is EstadoContratoAcceso.Activo or EstadoContratoAcceso.Suspendido
            && c.FechaFin is { } fechaFin && fechaFin >= hoy && fechaFin.DayNumber - hoy.DayNumber <= 30);
        var resultado = await handler.Handle(new ObtenerContratosAccesoQuery(SoloProximosAVencer: true), CancellationToken.None);

        resultado.Select(c => c.Id).Should().Equal(previstosPorLaWeb.Select(c => c.Id));
        resultado.Select(c => c.Id).Should().BeEquivalentTo([activo.Id, suspendido.Id]);
    }

    [Fact]
    public async Task El_filtro_por_Empresa_contratista_va_por_las_participaciones_activas_y_el_listado_las_trae_todas()
    {
        // IN-44, parte 2a. El contrato nace con _contratista; entra otra el mismo día de inicio y _contratista se retira ese
        // día (D3: el relevo cubre el día de la retirada); una tercera, dada de alta a futuro, se anula. La columna de
        // compatibilidad sigue siendo _contratista.
        var otra = Guid.NewGuid();
        var anulada = Guid.NewGuid();
        var ahora = DateTime.UtcNow;
        var contrato = ContratoAcceso.Crear(_cliente.Id, _centro.Id, _contratista.Id, Inicio, null, null);
        contrato.AnadirParticipacion(otra, Inicio);
        contrato.RetirarParticipacion(_contratista.Id, Inicio, Guid.NewGuid(), ahora);
        contrato.AnadirParticipacion(anulada, DiaDeNegocio.Hoy().AddDays(10));
        contrato.AnularParticipacion(anulada, Guid.NewGuid(), ahora);
        // La otra Empresa contratista también está en un contrato de un Cliente empresarial fuera de alcance: esa
        // participación no abre el contrato.
        var fueraDeAlcance = ContratoAcceso.Crear(_otroCliente.Id, _centroDeOtroCliente.Id, _contratista.Id, Inicio, null, null);
        fueraDeAlcance.AnadirParticipacion(otra, Inicio.AddDays(1));
        var contexto = new ContratosAccesoQueryContextFalso();
        contexto.ListaContratos.AddRange([contrato, fueraDeAlcance]);
        var handler = new ObtenerContratosAccesoQueryHandler(contexto, AlcanceSinAcceso(_cliente.Id), new PoliticaNotaInternaFalsa(true), new AutorizacionInboundQuePermite(),
            ContarAsignacionesPendientesQueryTests.RecuentoParaPruebas());

        (await handler.Handle(new ObtenerContratosAccesoQuery(EmpresaContratistaId: otra), CancellationToken.None))
            .Select(c => c.Id).Should().Equal([contrato.Id], "la otra tiene una participación activa en él, y el contrato fuera de alcance no sale");
        (await handler.Handle(new ObtenerContratosAccesoQuery(EmpresaContratistaId: _contratista.Id), CancellationToken.None))
            .Should().BeEmpty("su participación está retirada, aunque siga en la columna de compatibilidad del contrato");
        (await handler.Handle(new ObtenerContratosAccesoQuery(EmpresaContratistaId: anulada), CancellationToken.None))
            .Should().BeEmpty("una participación anulada no cuenta");

        var dto = (await handler.Handle(new ObtenerContratosAccesoQuery(), CancellationToken.None)).Should().ContainSingle().Subject;
        dto.EmpresaContratistaId.Should().Be(_contratista.Id);
        dto.Participaciones.Select(p => (p.EmpresaContratistaId, p.Estado, p.FechaAlta, p.FechaRetirada)).Should().Equal(new[]
        {
            (_contratista.Id, EstadoParticipacionContrato.Retirada, Inicio, (DateOnly?)Inicio),
            (otra, EstadoParticipacionContrato.Activa, Inicio, (DateOnly?)null),
            (anulada, EstadoParticipacionContrato.Anulada, DiaDeNegocio.Hoy().AddDays(10), (DateOnly?)null),
        });

        var porId = await new ObtenerContratoAccesoPorIdQueryHandler(contexto, AlcanceSinAcceso(_cliente.Id), new PoliticaNotaInternaFalsa(true), new AutorizacionInboundQuePermite())
            .Handle(new ObtenerContratoAccesoPorIdQuery(contrato.Id), CancellationToken.None);
        porId!.Participaciones.Select(p => p.EmpresaContratistaId).Should().Equal(_contratista.Id, otra, anulada);
    }
}
