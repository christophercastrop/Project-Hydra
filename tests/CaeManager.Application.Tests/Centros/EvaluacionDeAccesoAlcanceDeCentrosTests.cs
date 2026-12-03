using CaeManager.Application.Centros;
using CaeManager.Application.Tests.Clientes;
using CaeManager.Application.Tests.Documentos;
using CaeManager.Domain.Common;
using CaeManager.Domain.Documentos;
using FluentAssertions;

namespace CaeManager.Application.Tests.Centros;

/// <summary>
/// El alcance de Centros de <see cref="EvaluacionDeAccesoPorCentroService"/> (los Centros pedidos y los visibles para el
/// usuario) se aplica en la consulta de requisitos bloqueantes desde R-03, y no después de traer todos los del Tenant. El
/// resultado tiene que ser el mismo: pedir unos Centros da exactamente lo que la evaluación completa da para esos Centros,
/// con documentos vigentes y vencidos, requisitos de Trabajador y de Empresa, y filas que no bloquean (sin marca o de un
/// ámbito sin sujeto) fuera. El aislamiento entre Tenants lo da RLS y se prueba bajo PostgreSQL en
/// <c>EvaluacionDeAccesoAlcanceDeCentrosEnSqlTests</c>.
/// </summary>
public class EvaluacionDeAccesoAlcanceDeCentrosTests
{
    private readonly MundoAcreditaciones _mundo = new();
    private readonly Domain.Centros.Centro _norte;
    private readonly Domain.Centros.Centro _sur;
    private readonly Domain.Centros.Centro _sinBloqueos;

    /// <summary>
    /// Norte y Sur exigen, con bloqueo de acceso, una Formación (Trabajador) y un Seguro (Empresa); Norte marca además un
    /// tipo de Vehículo, que no tiene sujeto y no bloquea. El tercer Centro incluye la Formación sin marca de bloqueo. Ana
    /// está en Norte y en Sur con la Formación vigente; Beto, en Sur con la Formación vencida; Carla, en el tercer Centro.
    /// </summary>
    public EvaluacionDeAccesoAlcanceDeCentrosTests()
    {
        _norte = _mundo.Centro("Planta Norte");
        _sur = _mundo.Centro("Planta Sur");
        _sinBloqueos = _mundo.Centro("Almacén");
        var formacion = _mundo.Tipo(RequisitoDocumental.Si, AmbitoAplicacion.Trabajador, "Formación PRL");
        var seguro = _mundo.Tipo(RequisitoDocumental.Si, AmbitoAplicacion.Empresa, "Seguro RC");
        var itv = _mundo.Tipo(RequisitoDocumental.Si, AmbitoAplicacion.Vehiculo, "ITV");

        foreach (var centro in new[] { _norte, _sur })
        {
            Bloqueante(formacion, centro);
            Bloqueante(seguro, centro);
        }
        Bloqueante(itv, _norte);
        _mundo.TiposDocumentoContexto.ListaTiposDocumentoCentros.Add(
            new TipoDocumentoCentro(formacion.Id, _sinBloqueos.Id, incluido: true, bloqueaAcceso: false));

        var ana = _mundo.Trabajador("12345678Z");
        var beto = _mundo.Trabajador("87654321X");
        var carla = _mundo.Trabajador("11111111H");
        _mundo.Asignacion(ana, _norte);
        _mundo.Asignacion(ana, _sur);
        _mundo.Asignacion(beto, _sur);
        _mundo.Asignacion(carla, _sinBloqueos);

        _mundo.DocumentoDe(ana, formacion);
        var hoy = DiaDeNegocio.Hoy();
        _mundo.DocumentosContexto.ListaDocumentos.Add(
            Documento.DeTrabajador(beto.Id, formacion.Id, hoy.AddYears(-2), VigenciaDocumento.VenceEl(hoy.AddDays(-30))));
        _mundo.DocumentoDeEmpresa(seguro);
        _mundo.DocumentoDe(carla, formacion);
    }

    [Fact]
    public async Task Control_la_evaluacion_completa_tiene_requisitos_en_los_dos_Centros_bloqueantes_y_nada_mas()
    {
        var completa = await Servicio().EvaluarAsync(null, CancellationToken.None);

        completa.Requisitos.Select(r => r.CentroId).Distinct().Should().BeEquivalentTo([_norte.Id, _sur.Id],
            "el tercer Centro no marca nada como bloqueante: si los dos Centros no aparecieran, los tests de restricción no probarían nada");
        completa.Requisitos.Should().HaveCount(6, "Ana en Norte (2), Ana en Sur (2) y Beto en Sur (2); el tipo de Vehículo no bloquea");
        completa.Requisitos.Should().Contain(r => ReglaBloqueoDeAcceso.Bloquea(r.Resultado.Situacion), "la Formación vencida de Beto bloquea");
        completa.Requisitos.Should().Contain(r => r.Resultado.Situacion == SituacionDeRequisitoBloqueante.Cumplido, "la de Ana cumple");
    }

    [Fact]
    public async Task Pedir_un_Centro_da_lo_mismo_que_la_evaluacion_completa_en_ese_Centro()
    {
        var completa = await Servicio().EvaluarAsync(null, CancellationToken.None);

        foreach (var centro in new[] { _norte, _sur, _sinBloqueos })
        {
            var deUno = await Servicio().EvaluarAsync([centro.Id], CancellationToken.None);

            deUno.Requisitos.Should().BeEquivalentTo(completa.Requisitos.Where(r => r.CentroId == centro.Id), centro.Nombre);
            deUno.Asignaciones.Should().BeEquivalentTo(completa.Asignaciones.Where(a => a.CentroId == centro.Id), centro.Nombre);
        }
    }

    [Fact]
    public async Task El_alcance_del_usuario_restringe_igual_que_pedir_sus_Centros()
    {
        var completa = await Servicio().EvaluarAsync(null, CancellationToken.None);
        var soloSur = Servicio(new AlcanceDatosServiceFalso(tieneAccesoTotal: false, centroIdsVisibles: [_sur.Id]));

        var todosLosVisibles = await soloSur.EvaluarAsync(null, CancellationToken.None);
        var pedidosLosDos = await soloSur.EvaluarAsync([_norte.Id, _sur.Id], CancellationToken.None);
        var pedidoUnoNoVisible = await soloSur.EvaluarAsync([_norte.Id], CancellationToken.None);

        var delSur = completa.Requisitos.Where(r => r.CentroId == _sur.Id).ToList();
        delSur.Should().NotBeEmpty();
        todosLosVisibles.Requisitos.Should().BeEquivalentTo(delSur, "null pide todos los visibles: solo Sur");
        pedidosLosDos.Requisitos.Should().BeEquivalentTo(delSur, "los dos filtros se cumplen a la vez: Norte se pide pero no es visible");
        pedidoUnoNoVisible.Should().BeSameAs(EvaluacionDeAccesoPorCentro.Vacia, "un Centro pedido que el usuario no alcanza no da nada");
    }

    [Fact]
    public async Task Una_lista_vacia_de_Centros_pedidos_o_visibles_no_da_nada()
    {
        (await Servicio().EvaluarAsync([], CancellationToken.None)).Should().BeSameAs(EvaluacionDeAccesoPorCentro.Vacia,
            "una lista vacía restringe a ningún Centro; no es «todos»");
        (await Servicio(new AlcanceDatosServiceFalso(tieneAccesoTotal: false, centroIdsVisibles: [])).EvaluarAsync(null, CancellationToken.None))
            .Should().BeSameAs(EvaluacionDeAccesoPorCentro.Vacia, "sin Centros visibles no hay nada que evaluar");
    }

    /// <summary>
    /// Solo el resultado: que la evaluación de Trabajadores en un Centro no <b>trae</b> filas de otros Centros no se ve en
    /// el resultado (se cruzan por el Centro del participante) y lo mide el test de integración por su etiqueta SQL.
    /// </summary>
    [Fact]
    public async Task La_evaluacion_del_Tenant_por_Centros_y_la_de_Trabajadores_en_un_Centro_solo_devuelven_ese_Centro()
    {
        var completa = await Servicio().EvaluarAsync(null, CancellationToken.None);
        var servicio = Servicio(new AlcanceDatosServiceFalso(tieneAccesoTotal: false, centroIdsVisibles: []));

        var delTenant = await servicio.EvaluarCentrosAsync([_norte.Id], CancellationToken.None);
        delTenant.Requisitos.Should().BeEquivalentTo(completa.Requisitos.Where(r => r.CentroId == _norte.Id),
            "la evaluación del Tenant no aplica el alcance del usuario, pero sí los Centros pedidos");

        var trabajadoresDelSur = completa.Requisitos.Where(r => r.CentroId == _sur.Id).Select(r => r.TrabajadorId).Distinct().ToList();
        var enNorte = await servicio.EvaluarTrabajadoresEnCentroAsync(_norte.Id, trabajadoresDelSur, CancellationToken.None);
        enNorte.Should().NotBeEmpty();
        enNorte.Should().OnlyContain(r => r.CentroId == _norte.Id, "solo los requisitos de Norte, aunque Sur exija los mismos tipos");
        enNorte.Select(r => r.TrabajadorId).Distinct().Should().BeEquivalentTo(trabajadoresDelSur,
            "el sello de la Visita evalúa a sus participantes, estén o no asignados al Centro");
    }

    private void Bloqueante(TipoDocumento tipo, Domain.Centros.Centro centro) =>
        _mundo.TiposDocumentoContexto.ListaTiposDocumentoCentros.Add(
            new TipoDocumentoCentro(tipo.Id, centro.Id, incluido: true, bloqueaAcceso: true));

    private EvaluacionDeAccesoPorCentroService Servicio(AlcanceDatosServiceFalso? alcance = null) =>
        new(_mundo.CentrosContexto, _mundo.TiposDocumentoContexto, _mundo.TrabajadoresContexto,
            _mundo.AsignacionesContexto, _mundo.DocumentosContexto, alcance ?? new AlcanceDatosServiceFalso());
}
