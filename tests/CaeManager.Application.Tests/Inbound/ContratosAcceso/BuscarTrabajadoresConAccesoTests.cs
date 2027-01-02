using CaeManager.Application.Common;
using CaeManager.Application.Inbound.Autorizacion;
using CaeManager.Application.Inbound.ContratosAcceso.AptosHoy;
using CaeManager.Application.Inbound.ContratosAcceso.EvidenciasInbound;
using CaeManager.Application.Inbound.ContratosAcceso.Queries.ObtenerDatosDeFilasContratoAcceso;
using CaeManager.Application.Inbound.PerfilesTrabajador;
using CaeManager.Application.Tests.Clientes;
using CaeManager.Application.Tests.Inbound.Requisitos;
using CaeManager.Application.Tests.Integraciones;
using CaeManager.Application.Tests.TiposDocumento;
using CaeManager.Domain.Common;
using CaeManager.Domain.Documentos;
using CaeManager.Domain.Inbound.AccesoFisico;
using CaeManager.Domain.Inbound.ConsentimientoLectura;
using CaeManager.Domain.Inbound.CatalogoBase;
using CaeManager.Domain.Inbound.ContratosAcceso;
using CaeManager.Domain.Inbound.EvidenciasInbound;
using CaeManager.Domain.Inbound.Requisitos;
using CaeManager.Domain.Trabajadores;
using FluentAssertions;
using MediatR;
using Xunit;

namespace CaeManager.Application.Tests.Inbound.ContratosAcceso;

/// <summary>
/// Búsqueda global de un Trabajador de una Empresa contratista. Comprueba cuándo se puede mostrar el estado de
/// «Aptos hoy» sin leer el Perfil del Trabajador. El Centro exige la aptitud médica. Los datos son ficticios.
/// </summary>
public class BuscarTrabajadoresConAccesoTests
{
    // Miércoles 17/11/2026, 11:00 en Madrid (10:00 UTC).
    private static readonly DateTimeOffset Ahora = new(2026, 11, 17, 10, 0, 0, TimeSpan.Zero);

    private readonly Guid _tenant = Guid.NewGuid();
    private readonly Guid _tenantContratista = Guid.NewGuid();
    private readonly Guid _cliente = Guid.NewGuid();
    private readonly Guid _centro = Guid.NewGuid();
    private readonly Guid _pilar = Guid.NewGuid();
    private readonly ContratosAccesoQueryContextFalso _contratos = new();
    private readonly TiposDocumentoQueryContextFalso _tipos = new();
    private readonly PlantillaRequisitosRepositorioFalso _plantillas = new();
    private readonly List<EvidenciaInbound> _evidencias = [];
    private readonly MediadorDeNombres _mediador;
    private readonly TipoDocumento _aptitud;
    private readonly ContratoAcceso _contrato;

    public BuscarTrabajadoresConAccesoTests()
    {
        _mediador = new MediadorDeNombres(_contratos);
        _aptitud = new TipoDocumento("Certificado de aptitud médica", 12, aplicaVencimientoAutomatico: true, orden: 1,
            AmbitoAplicacion.Trabajador, sensibilidad: SensibilidadDocumental.CategoriaEspecialSalud);
        _aptitud.EstablecerGrupo(GrupoTipoDocumento.VigilanciaDeLaSalud);
        _aptitud.EstablecerSoloConclusionAptitud(true);
        _tipos.ListaTiposDocumento.Add(_aptitud);
        _contrato = Contrato(_centro);
    }

    [Fact]
    public async Task La_busqueda_no_abre_perfiles_aunque_haya_plantillas_individuales()
    {
        Dar(_pilar, "Pilar Sanjuán Aznar");
        _plantillas.Plantillas.Add(TenantDeEntidad.Fijar(PlantillaRequisitos.ParaPuesto(PuestoCatalogo.Nuevo("montaje", "Montaje")), _tenant));

        var fila = (await Buscar("pilar")).Trabajadores.Should().ContainSingle().Subject;
        fila.TrabajadorId.Should().Be(_pilar);
        fila.Estado.Should().BeNull();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Un_documento_individual_que_falta_impide_afirmar_Apto_sin_abrir_el_Perfil_del_Trabajador(bool porActividad)
    {
        using var reloj = DiaDeNegocio.FijarRelojEnEsteFlujo(new RelojFijo());
        Dar(_pilar, "Pilar Sanjuán Aznar");
        var actividad = new ActividadCatalogo("montaje", "Montaje");
        var riesgo = RiesgoCatalogo.Nuevo("altura", "Altura");
        var perfil = new PerfilLeidoParaSimulacion(_tenant, _contrato.Id, _tenantContratista, _pilar,
            Guid.NewGuid(), [actividad.Id], [riesgo.Id]);
        var ficha = new ObtenerAptosHoyDelCentroQueryHandler(_contratos, new EvidenciasFalsas(_evidencias),
            new PlantillasDeFicha(_plantillas, perfil), _tipos, new AlcanceDatosServiceFalso(), new AutorizacionInboundQuePermite());
        async Task<EstadoAptitudInbound> EnFicha() =>
            (await ficha.Handle(new ObtenerAptosHoyDelCentroQuery(_centro), default)).Single().Estado;
        async Task<EstadoAptitudInbound?> EnBusqueda() => (await Buscar("pilar")).Trabajadores.Single().Estado;

        (await EnFicha()).Should().Be(EstadoAptitudInbound.Apto);
        (await EnBusqueda()).Should().Be(EstadoAptitudInbound.Apto);

        var plantilla = porActividad ? PlantillaRequisitos.ParaActividad(actividad) : PlantillaRequisitos.ParaRiesgo(riesgo);
        var tipo = new TipoDocumento("Formación", null, false, 2, AmbitoAplicacion.Trabajador,
            sensibilidad: SensibilidadDocumental.DatosPersonales);
        _tipos.ListaTiposDocumento.Add(tipo);
        TenantDeEntidad.Fijar(plantilla.AnadirRequisito(tipo, null, new AtributosRequisito(OrigenRequisito.PropioTenant,
            ModoVigenciaRequisito.LaPoneElDocumento, null, null, true, null, DestinatarioRequisito.Todos,
            TiposContratacion.Todos, [], AmbitoDocumentoRequisito.GeneralTec)), _tenant).AnadidoEl(new DateOnly(2026, 1, 1));
        _plantillas.Plantillas.Add(TenantDeEntidad.Fijar(plantilla, _tenant));

        (await EnFicha()).Should().Be(EstadoAptitudInbound.NoApto);
        (await EnBusqueda()).Should().BeNull();
        plantilla.Retirar();
        (await EnBusqueda()).Should().Be(EstadoAptitudInbound.Apto);
    }

    [Fact]
    public async Task Solo_las_plantillas_del_Tenant_del_Cliente_empresarial_obligan_a_consultar_la_ficha_en_tolerancia()
    {
        Dar(_pilar, "Pilar Sanjuán Aznar");
        ExigirEntregaDeEpi(new DateOnly(2025, 11, 10));
        var riesgo = RiesgoCatalogo.Nuevo("altura", "Altura");
        _plantillas.Plantillas.Add(TenantDeEntidad.Fijar(PlantillaRequisitos.ParaRiesgo(riesgo), Guid.NewGuid()));
        (await Buscar("pilar")).Trabajadores.Single().Estado.Should().Be(EstadoAptitudInbound.EnTolerancia);
        (await Buscar("pilar", autorizacion: new SoloLectura())).Trabajadores.Single().Estado.Should().Be(EstadoAptitudInbound.Apto);

        _plantillas.Plantillas.Add(TenantDeEntidad.Fijar(PlantillaRequisitos.ParaRiesgo(riesgo), _tenant));
        (await Buscar("pilar")).Trabajadores.Single().Estado.Should().BeNull();
        (await Buscar("pilar", autorizacion: new SoloLectura())).Trabajadores.Single().Estado.Should().BeNull();
    }

    [Fact]
    public async Task Encuentra_por_parte_del_nombre_y_la_fila_solo_lleva_nombre_Empresa_Centro_y_si_puede_entrar()
    {
        Dar(_pilar, "Pilar Sanjuán Aznar");

        var resultado = await Buscar("  sanjuán ");

        resultado.HayMas.Should().BeFalse();
        resultado.Trabajadores.Should().Equal(
            new TrabajadorConAccesoDto(_pilar, _centro, "Pilar Sanjuán Aznar", "Empresa contratista", "Centro", EstadoAptitudInbound.Apto));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Quien_no_puede_entrar_por_un_requisito_de_salud_sale_sin_ninguna_pista_del_motivo(bool enCorreccion)
    {
        Dar(_pilar, "Pilar Sanjuán Aznar", conclusion: ConclusionAptitud.NoApto);
        if (enCorreccion)
            _evidencias.Single().Rechazar(CausaRechazoEvidenciaInbound.DatosErroneos, "No corresponde", Guid.NewGuid(), Ahora.UtcDateTime);

        var fila = (await Buscar("pilar")).Trabajadores.Should().ContainSingle().Subject;

        fila.Estado.Should().Be(EstadoAptitudInbound.NoApto);
        typeof(TrabajadorConAccesoDto).GetProperties().Select(p => p.Name).Should().BeEquivalentTo(
            ["TrabajadorId", "CentroId", "Nombre", "EmpresaContratista", "Centro", "Estado"],
            "ni documento de identidad, ni requisito, ni causa, ni fecha");
        fila.ToString().Should().NotContain("12345678Z").And.NotContain("aptitud");
    }

    [Theory]
    [InlineData("12345678Z", true)]
    [InlineData("12.345.678-z", true)]
    [InlineData("12345678A", false)]
    [InlineData("5678Z", false)]
    [InlineData("678Z", false)]
    [InlineData("12345678", false)]
    [InlineData("87654321X", false)]
    [InlineData("B12345674", false)]
    [InlineData("p", false)]
    [InlineData("  ", false)]
    public async Task El_documento_solo_se_busca_completo_y_valido(string termino, bool encontrado)
    {
        Dar(_pilar, "Pilar Sanjuán Aznar", documento: "12345678-Z");

        (await Buscar(termino)).Trabajadores.Should().HaveCount(encontrado ? 1 : 0);
    }

    [Theory]
    [InlineData("12345678Z", true)]
    [InlineData("12.345.678-z", true)]
    [InlineData("87654321X", true)]
    [InlineData("12345678A", false)]
    [InlineData("5678Z", false)]
    public async Task Buscar_por_documento_exige_poder_validar_y_lo_que_se_responde_no_depende_de_los_datos(string termino, bool avisa)
    {
        Dar(_pilar, "Pilar Sanjuán Aznar");
        var evidencias = new EvidenciasFalsas(_evidencias);

        (await Buscar(termino, autorizacion: new SoloLectura(), evidencias: evidencias))
            .Should().BeEquivalentTo(TrabajadoresConAccesoDto.Vacio with { SoloPorNombre = avisa });

        if (avisa)
            evidencias.Consultas.Should().Be(0);
        _contratos.TenantsTecConsultados.Should().BeEmpty();
        _mediador.Enviados.Should().BeEmpty();
        (await Buscar("pilar", autorizacion: new SoloLectura(), evidencias: evidencias)).Trabajadores.Should().ContainSingle();
        evidencias.Consultas.Should().BePositive("control: por nombre sí se consulta");
        (await Buscar("12345678Z")).SoloPorNombre.Should().BeFalse();
    }

    [Fact]
    public async Task La_cartera_se_vuelve_a_leer_en_cada_busqueda()
    {
        Dar(_pilar, "Pilar Sanjuán Aznar");
        var visibles = new List<Guid> { _centro };
        var retirada = new Retirada(visibles);

        await SinPistas("pilar", Cartera(visibles, [_cliente]), retirada);

        retirada.Veces.Should().Be(1);
    }

    [Fact]
    public async Task Fuera_de_la_cartera_del_actor_no_hay_nada_que_enseñar()
    {
        Dar(_pilar, "Pilar Sanjuán Aznar");

        (await Buscar("pilar", Cartera([_centro], [_cliente]))).Trabajadores.Should().ContainSingle();
        await SinPistas("pilar", Cartera([], [_cliente]));
        await SinPistas("pilar", Cartera([Guid.NewGuid()], [_cliente]));
        await SinPistas("pilar", Cartera([_centro], []));
        await SinPistas("pilar", new AlcanceDatosServiceFalso(ladoDeGestion: false));
    }

    [Fact]
    public async Task Sin_permiso_de_leer_sin_Tenant_o_desde_otro_Tenant_no_hay_nada_y_no_se_lee_ninguna_asignacion()
    {
        Dar(_pilar, "Pilar Sanjuán Aznar");

        foreach (var respuesta in new[]
                 {
                     await Buscar("pilar", autorizacion: new SinCapacidad()),
                     await Buscar("pilar", tenant: new TenantFijo(null)),
                     await Buscar("pilar", tenant: new TenantFijo(Guid.Empty)),
                     await Buscar("pilar", tenant: new TenantFijo(Guid.NewGuid())),
                 })
            respuesta.Should().BeEquivalentTo(TrabajadoresConAccesoDto.Vacio);

        _contratos.TenantsTecConsultados.Should().BeEmpty();
        _mediador.Enviados.Should().BeEmpty();
    }

    [Theory]
    [InlineData(EstadoAsignacionTrabajadorContrato.PendienteDeConfirmar)]
    [InlineData(EstadoAsignacionTrabajadorContrato.Rechazada)]
    public async Task Sin_la_asignacion_individual_confirmada_no_sale(EstadoAsignacionTrabajadorContrato estado)
    {
        _contratos.SembrarAsignacion(_contrato, _tenantContratista, _pilar, estado);
        Dar(_pilar, "Pilar Sanjuán Aznar");

        await SinPistas("pilar");
    }

    [Fact]
    public async Task Con_la_asignacion_retirada_deja_de_salir()
    {
        Dar(_pilar, "Pilar Sanjuán Aznar");
        (await Buscar("pilar")).Trabajadores.Should().ContainSingle();

        _contratos.AsignacionesIndividuales.Clear();

        await SinPistas("pilar");
    }

    [Theory]
    [InlineData("suspendido")]
    [InlineData("finalizado")]
    [InlineData("centro de baja")]
    public async Task Con_el_contrato_no_vigente_o_el_Centro_de_baja_no_sale(string caso)
    {
        Dar(_pilar, "Pilar Sanjuán Aznar");
        if (caso == "suspendido")
            _contrato.Suspender();
        else if (caso == "finalizado")
            _contrato.Finalizar(new DateOnly(2026, 6, 30));
        else
            _contratos.CentrosDeBaja.Add(_centro);

        await SinPistas("pilar");
    }

    [Fact]
    public async Task Hay_una_fila_por_Trabajador_y_Centro_y_solo_de_los_Centros_visibles()
    {
        var otro = Contrato(Guid.NewGuid());
        var ajeno = Contrato(Guid.NewGuid());
        foreach (var contrato in new[] { _contrato, Contrato(_centro), otro, ajeno })
            Dar(_pilar, "Pilar Sanjuán Aznar", contrato: contrato);

        var filas = (await Buscar("pilar", Cartera([_centro, otro.CentroId], [_cliente]))).Trabajadores;

        filas.Select(f => (f.TrabajadorId, f.CentroId)).Should().BeEquivalentTo([(_pilar, _centro), (_pilar, otro.CentroId)]);
    }

    [Theory]
    [InlineData(5, 5, false)]
    [InlineData(6, 5, true)]
    [InlineData(40, 5, true)]
    public async Task Enseña_cinco_como_mucho_y_dice_si_hay_mas(int trabajadores, int filas, bool hayMas)
    {
        for (var i = 0; i < trabajadores; i++)
            Dar(Guid.NewGuid(), $"Pilar Número {i:00}");

        var resultado = await Buscar("pilar");

        resultado.Trabajadores.Should().HaveCount(filas);
        resultado.Trabajadores.Select(t => t.Nombre).Should().BeInAscendingOrder();
        resultado.HayMas.Should().Be(hayMas);
    }

    [Fact]
    public async Task Los_que_ya_no_estan_asignados_no_tapan_a_los_que_si()
    {
        for (var i = 0; i < 30; i++)
            Dar(Guid.NewGuid(), $"Pilar Anterior {i:00}");
        _contratos.AsignacionesIndividuales.Clear();
        Dar(_pilar, "Pilar Sanjuán Aznar");

        var resultado = await Buscar("pilar");

        resultado.Trabajadores.Should().ContainSingle().Which.TrabajadorId.Should().Be(_pilar);
        resultado.HayMas.Should().BeFalse();
        resultado.Incompleta.Should().BeFalse();
    }

    [Theory]
    [InlineData(200, 0, false)]
    [InlineData(201, 0, true)]
    [InlineData(199, 2, true)]
    [InlineData(199, 1, false)]
    public async Task Si_quedan_candidatos_sin_mirar_lo_dice_aunque_no_haya_ninguna_fila(int sinAsignar, int asignados, bool incompleta)
    {
        for (var i = 0; i < sinAsignar; i++)
            Dar(Guid.NewGuid(), $"Pilar Anterior {i:000}");
        _contratos.AsignacionesIndividuales.Clear();
        for (var i = 0; i < asignados; i++)
            Dar(Guid.NewGuid(), $"Pilar Vigente {i}");

        var resultado = await Buscar("pilar");

        resultado.Trabajadores.Should().HaveCount(Math.Min(asignados, 1), "solo se miran los 200 primeros");
        resultado.Incompleta.Should().Be(incompleta);
        resultado.HayMas.Should().BeFalse();
        (await Buscar("pilar vigente")).Incompleta.Should().BeFalse("un nombre más completo los alcanza");
    }

    [Fact]
    public async Task El_primer_cotejo_no_adelanta_otro_origen_de_la_misma_pareja_de_Trabajador_y_Centro()
    {
        var otro = Guid.NewGuid();
        Dar(_pilar, "Pilar Anterior", contrato: Contrato(_centro, otro), tenantContratista: otro);
        _contratos.AsignacionesIndividuales.Clear();
        Dar(_pilar, "Pilar Actual");

        (await Buscar("pilar")).Trabajadores.Should().ContainSingle().Which.TrabajadorId.Should().Be(_pilar);

        // La evaluación posterior de aptitud sí comprueba todos los contratos de la pareja elegida.
        _contratos.OrigenesPorLote.First().Should().Equal(_tenantContratista);
    }

    [Fact]
    public async Task La_confirmacion_y_la_evaluacion_de_varios_Trabajadores_comparten_una_instantanea_de_lectura()
    {
        var otroTec = Guid.NewGuid();
        var otra = Guid.NewGuid();
        Dar(_pilar, "Pilar Sanjuán Aznar");
        Dar(otra, "Pilar Martínez", contrato: Contrato(_centro, otroTec), tenantContratista: otroTec);
        _contratos.AlLeerAsignaciones = _ => _contratos.DentroDeInstantanea.Should().BeTrue();

        var resultado = await Buscar("pilar");

        resultado.Trabajadores.Select(t => t.TrabajadorId).Should().BeEquivalentTo(new[] { _pilar, otra });
        _contratos.OrigenesPorLote.First().Should().BeEquivalentTo(new[] { _tenantContratista, otroTec });
        _contratos.InstantaneasAbiertas.Should().Be(1);
    }

    [Fact]
    public async Task Al_reintentar_la_busqueda_se_descartan_las_filas_del_intento_anterior()
    {
        Dar(_pilar, "Pilar Sanjuán Aznar");
        _contratos.EntreIntentos = () => _contratos.AsignacionesIndividuales.Clear();

        await SinPistas("pilar");
        _mediador.Enviados.Should().ContainSingle("el primer intento sí encontró a la Trabajadora");
    }

    [Fact]
    public async Task Si_cambia_el_Tenant_propietario_entre_intentos_no_se_repite_el_cotejo()
    {
        Dar(_pilar, "Pilar Sanjuán Aznar");
        var tenant = new TenantFijo(_tenant);
        _contratos.EntreIntentos = () =>
        {
            tenant.TenantId = Guid.NewGuid();
            _contratos.AlLeerAsignaciones = _ => throw new InvalidOperationException("Se repitió el cotejo con otro Tenant.");
        };

        (await Buscar("pilar", tenant: tenant)).Should().BeEquivalentTo(TrabajadoresConAccesoDto.Vacio);
        _mediador.Enviados.Should().ContainSingle();
    }

    [Fact]
    public async Task Si_cambia_el_Tenant_propietario_durante_el_cotejo_no_se_piden_nombres_ni_se_entregan_filas()
    {
        Dar(_pilar, "Pilar Sanjuán Aznar");
        var tenant = new TenantFijo(_tenant);
        var otro = Guid.NewGuid();
        _contratos.AlLeerAsignaciones = _ => tenant.TenantId = otro;

        (await Buscar("pilar", tenant: tenant)).Should().BeEquivalentTo(TrabajadoresConAccesoDto.Vacio);
        tenant.TenantId.Should().Be(otro);
        _mediador.Enviados.Should().BeEmpty();
    }

    [Fact]
    public async Task Con_muchas_Empresas_contratistas_solo_se_leen_las_asignaciones_que_hacen_falta()
    {
        for (var i = 0; i < 25; i++)
        {
            var tec = Guid.NewGuid();
            Dar(Guid.NewGuid(), $"Pilar Número {i:00}", contrato: Contrato(_centro, tec), tenantContratista: tec);
        }

        (await Buscar("pilar")).HayMas.Should().BeTrue();

        _contratos.TenantsTecConsultados.Distinct().Should().HaveCount(BuscarTrabajadoresConAccesoQueryHandler.Limite + 1);
    }

    [Fact]
    public async Task Una_identidad_anterior_que_la_ficha_ya_no_enseña_no_da_fila()
    {
        Dar(_pilar, "Pilar Anterior", documento: "87654321X", validada: Ahora.AddDays(-20));
        Dar(_pilar, "Pilar Sanjuán Aznar");

        await SinPistas("anterior");
        await SinPistas("87654321X");
        (await Buscar("sanjuán")).Trabajadores.Should().ContainSingle();
    }

    /// <summary>
    /// Dos contratos vigentes en el mismo Centro con identidades y Empresas distintas: el anterior deja fuera al Trabajador por su
    /// «No apto» vigente o, si ya caducó, es el único en regla, porque corta el apto anterior del otro. La búsqueda encuentra por el nombre que la ficha
    /// enseña a ese mismo actor, y solo por ese, y cita la Empresa del mismo contrato.
    /// </summary>
    [Theory]
    [InlineData(true, false, "Pilar Anterior", "sanjuán")]
    [InlineData(true, true, "Pilar Anterior", "sanjuán")]
    [InlineData(false, false, "Pilar Sanjuán Aznar", "anterior")]
    [InlineData(false, true, "Pilar Sanjuán Aznar", "anterior")]
    public async Task Con_varios_contratos_cita_y_encuentra_la_identidad_que_enseña_la_ficha(
        bool valida, bool porElCorte, string enseñado, string otro)
    {
        IAutorizacionInbound autorizacion = valida ? new AutorizacionInboundQuePermite() : new SoloLectura();
        var reciente = TenantDeEntidad.Fijar(
            ContratoAcceso.Crear(_cliente, _centro, Guid.NewGuid(), new DateOnly(2026, 6, 1), null, null), _tenant);
        reciente.VincularTenantContratista(_tenantContratista);
        _contratos.ListaContratos.Add(reciente);
        _mediador.EmpresaPorContrato[_contrato.Id] = "Empresa del anterior";
        _mediador.EmpresaPorContrato[reciente.Id] = "Empresa del reciente";
        Dar(_pilar, "Pilar Anterior", conclusion: ConclusionAptitud.NoApto, emision: new DateOnly(2026, 9, 1),
            vencimiento: porElCorte ? new DateOnly(2026, 10, 1) : null);
        if (porElCorte)
            Dar(_pilar, "Pilar Anterior", emision: new DateOnly(2026, 10, 15));
        Dar(_pilar, "Pilar Sanjuán Aznar", contrato: reciente, emision: new DateOnly(2026, 3, 1));

        var fila = (await Buscar(enseñado[6..], autorizacion: autorizacion)).Trabajadores.Should().ContainSingle().Subject;
        using var reloj = DiaDeNegocio.FijarRelojEnEsteFlujo(new RelojFijo());
        var enLaFicha = (await new ObtenerAptosHoyDelCentroQueryHandler(_contratos, new EvidenciasFalsas(_evidencias),
                new PlantillasRequisitosQueryContextFalso(_plantillas), _tipos, new AlcanceDatosServiceFalso(), autorizacion)
            .Handle(new ObtenerAptosHoyDelCentroQuery(_centro), CancellationToken.None)).Should().ContainSingle().Subject;

        enLaFicha.Nombre.Should().Be(enseñado, "control: es el nombre que da la ficha del Centro");
        enLaFicha.Estado.Should().Be(porElCorte ? EstadoAptitudInbound.Apto : EstadoAptitudInbound.NoApto);
        (fila.Nombre, fila.Estado, fila.EmpresaContratista).Should().Be(
            (enLaFicha.Nombre, (EstadoAptitudInbound?)enLaFicha.Estado, _mediador.EmpresaPorContrato[enLaFicha.ContratoAccesoId]));
        (await Buscar(otro, autorizacion: autorizacion)).Should().BeEquivalentTo(TrabajadoresConAccesoDto.Vacio);
    }

    [Theory]
    [InlineData(2, EstadoAptitudInbound.NoApto)]
    [InlineData(13, EstadoAptitudInbound.Apto)]
    public async Task El_No_apto_del_Centro_cuenta_aunque_ya_no_lo_pida_nadie_y_vence_como_decia_su_contrato(int meses, EstadoAptitudInbound esperado)
    {
        var actividad = new ActividadCatalogo("montaje-de-andamios", "Montaje de andamios");
        var plantilla = PlantillaRequisitos.ParaActividad(actividad);
        plantilla.AnadirRequisito(_aptitud, requisitoBase: null, new AtributosRequisito(OrigenRequisito.PropioTenant,
            ModoVigenciaRequisito.Fija, 12, null, true, null, DestinatarioRequisito.Todos, TiposContratacion.Todos, [],
            AmbitoDocumentoRequisito.GeneralTec)).AnadidoEl(new DateOnly(2026, 1, 1));
        var suspendido = Contrato(_centro);
        _plantillas.Plantillas.Clear();
        _plantillas.Plantillas.AddRange([PlantillaRequisitos.ParaCentro(_centro), TenantDeEntidad.Fijar(plantilla, _tenant)]);
        ExigirEntregaDeEpi(new DateOnly(2026, 9, 1));
        _contratos.SembrarAsignacion(_contrato, _tenantContratista, _pilar);
        _contratos.ListaActividades.Add(ActividadContrato.Anadir(suspendido.Id, actividad, Guid.NewGuid()));
        Dar(_pilar, "Pilar Sanjuán Aznar", ConclusionAptitud.NoApto, suspendido, emision: new DateOnly(2026, 11, 17).AddMonths(-meses));
        suspendido.Suspender();

        foreach (var autorizacion in new IAutorizacionInbound[] { new AutorizacionInboundQuePermite(), new SoloLectura() })
        {
            using var reloj = DiaDeNegocio.FijarRelojEnEsteFlujo(new RelojFijo());
            var ficha = new ObtenerAptosHoyDelCentroQueryHandler(_contratos, new EvidenciasFalsas(_evidencias),
                new PlantillasRequisitosQueryContextFalso(_plantillas), _tipos, new AlcanceDatosServiceFalso(), autorizacion);
            (await ficha.Handle(new ObtenerAptosHoyDelCentroQuery(_centro), default)).Single().Estado.Should().Be(esperado);
            var fila = (await Buscar("pilar", autorizacion: autorizacion)).Trabajadores.Should().ContainSingle().Subject;
            if (esperado == EstadoAptitudInbound.NoApto)
                fila.Estado.Should().Be(EstadoAptitudInbound.NoApto);
            else
                fila.Estado.Should().BeNull();
        }
    }

    [Fact]
    public async Task Basta_con_estar_en_regla_en_uno_de_los_contratos_asignados_del_Centro()
    {
        Dar(_pilar, "Pilar Sanjuán Aznar");
        _contratos.SembrarAsignacion(Contrato(_centro), _tenantContratista, _pilar);

        foreach (var autorizacion in new IAutorizacionInbound[] { new AutorizacionInboundQuePermite(), new SoloLectura() })
            (await Buscar("pilar", autorizacion: autorizacion)).Trabajadores.Should().ContainSingle()
                .Which.Estado.Should().Be(EstadoAptitudInbound.Apto);
    }

    [Fact]
    public async Task Una_Empresa_contratista_que_el_actor_no_puede_ver_queda_sin_nombre()
    {
        Dar(_pilar, "Pilar Sanjuán Aznar");
        _mediador.EmpresasVisibles = false;

        (await Buscar("pilar")).Trabajadores.Should().ContainSingle().Which.EmpresaContratista.Should().BeNull();
    }

    public enum Caso { Apto, NoApto, EnTolerancia, FueraDeTolerancia, Reemision, FichaBorradaConCredencial, FichaBorradaSinCredencial }

    [Theory]
    [InlineData(Caso.Apto, EstadoAptitudInbound.Apto, EstadoAptitudInbound.Apto)]
    [InlineData(Caso.NoApto, EstadoAptitudInbound.NoApto, EstadoAptitudInbound.NoApto)]
    [InlineData(Caso.EnTolerancia, EstadoAptitudInbound.EnTolerancia, EstadoAptitudInbound.Apto)]
    [InlineData(Caso.FueraDeTolerancia, EstadoAptitudInbound.NoApto, EstadoAptitudInbound.NoApto)]
    [InlineData(Caso.Reemision, EstadoAptitudInbound.NoApto, EstadoAptitudInbound.NoApto)]
    [InlineData(Caso.FichaBorradaConCredencial, EstadoAptitudInbound.NoApto, EstadoAptitudInbound.NoApto)]
    [InlineData(Caso.FichaBorradaSinCredencial, null, null)]
    public async Task Dice_lo_mismo_que_Aptos_hoy_a_quien_valida_y_a_quien_solo_consulta(
        Caso caso, EstadoAptitudInbound? aQuienValida, EstadoAptitudInbound? aQuienConsulta)
    {
        Dar(_pilar, "Pilar Sanjuán Aznar", conclusion: caso == Caso.NoApto ? ConclusionAptitud.NoApto : ConclusionAptitud.Apto);
        Dar(Guid.NewGuid(), "Otra Persona");
        // El 17/11/2026, lo emitido el 10/11/2025 lleva siete días vencido, y lo del 01/10/2025, más de quince.
        if (caso == Caso.EnTolerancia)
            ExigirEntregaDeEpi(new DateOnly(2025, 11, 10));
        else if (caso == Caso.FueraDeTolerancia)
            ExigirEntregaDeEpi(new DateOnly(2025, 10, 1));
        _contratos.Evidencias = _evidencias;
        if (caso is Caso.Reemision or Caso.FichaBorradaConCredencial)
            _contratos.Credenciales = [CredencialAcceso.Emitir(new CredencialAcceso.Sujeto(_tenantContratista, _pilar,
                "Pilar Sanjuán Aznar", "12345678Z"), Guid.NewGuid(), Ahora.UtcDateTime, serieAnterior: null)];
        if (caso == Caso.Reemision)
            _contratos.DocumentosActuales[(_tenantContratista, _pilar)] = "87654321X";
        else if (caso is Caso.FichaBorradaConCredencial or Caso.FichaBorradaSinCredencial)
            _contratos.FichasBorradas.Add((_tenantContratista, _pilar));

        foreach (var (autorizacion, esperado) in new (IAutorizacionInbound, EstadoAptitudInbound?)[]
                 { (new AutorizacionInboundQuePermite(), aQuienValida), (new SoloLectura(), aQuienConsulta) })
        {
            var fila = (await Buscar("pilar", autorizacion: autorizacion)).Trabajadores.SingleOrDefault();
            using var reloj = DiaDeNegocio.FijarRelojEnEsteFlujo(new RelojFijo());
            var enLaFicha = (await new ObtenerAptosHoyDelCentroQueryHandler(_contratos, new EvidenciasFalsas(_evidencias),
                    new PlantillasRequisitosQueryContextFalso(_plantillas), _tipos, new AlcanceDatosServiceFalso(), autorizacion)
                .Handle(new ObtenerAptosHoyDelCentroQuery(_centro), CancellationToken.None)).SingleOrDefault(a => a.TrabajadorId == _pilar);

            enLaFicha?.Estado.Should().Be(esperado, "control: es lo que dice la ficha del Centro");
            (enLaFicha is null).Should().Be(esperado is null);
            fila?.Estado.Should().Be(enLaFicha?.Estado);
            (fila?.Nombre, fila is null).Should().Be((enLaFicha?.Nombre, enLaFicha is null));
        }
    }

    private async Task SinPistas(string termino, IAlcanceDatosService? alcance = null, IInvalidadorAlcance? invalidador = null) =>
        (await Buscar(termino, alcance, invalidador: invalidador)).Should().BeEquivalentTo(TrabajadoresConAccesoDto.Vacio);

    private async Task<TrabajadoresConAccesoDto> Buscar(
        string termino, IAlcanceDatosService? alcance = null, IAutorizacionInbound? autorizacion = null, ITenantActual? tenant = null,
        IInvalidadorAlcance? invalidador = null, EvidenciasFalsas? evidencias = null)
    {
        using var reloj = DiaDeNegocio.FijarRelojEnEsteFlujo(new RelojFijo());
        return await new BuscarTrabajadoresConAccesoQueryHandler(_contratos, evidencias ?? new EvidenciasFalsas(_evidencias),
                new PlantillasDeBusqueda(_plantillas), _tipos, alcance ?? new AlcanceDatosServiceFalso(),
                autorizacion ?? new AutorizacionInboundQuePermite(), tenant ?? new TenantFijo(_tenant),
                invalidador ?? new InvalidadorAlcanceInerte(), _mediador)
            .Handle(new BuscarTrabajadoresConAccesoQuery(termino), CancellationToken.None);
    }

    private sealed class PlantillasDeFicha(PlantillaRequisitosRepositorioFalso repositorio, PerfilLeidoParaSimulacion perfil)
        : PlantillasRequisitosQueryContextFalso(repositorio), ILotePerfilesAsignados
    {
        public Task<IReadOnlyList<PerfilLeidoParaSimulacion>> LeerPerfilesAsync(
            (Guid Contrato, Guid Trabajador)[] pares, CancellationToken ct)
        {
            pares.Should().Contain((perfil.ContratoAccesoId, perfil.TrabajadorId));
            return Task.FromResult<IReadOnlyList<PerfilLeidoParaSimulacion>>([perfil]);
        }
    }

    private sealed class PlantillasDeBusqueda(PlantillaRequisitosRepositorioFalso repositorio)
        : PlantillasRequisitosQueryContextFalso(repositorio), ILotePerfilesAsignados
    {
        public Task<IReadOnlyList<PerfilLeidoParaSimulacion>> LeerPerfilesAsync(
            (Guid Contrato, Guid Trabajador)[] pares, CancellationToken ct) =>
            throw new InvalidOperationException("La búsqueda dejaría una traza de lectura de perfiles.");
    }

    // La Asignación de Cartera se retiró después de la última lectura: solo se ve si se invalida antes de volver a leerla.
    private sealed class Retirada(List<Guid> visibles) : IInvalidadorAlcance
    {
        public int Veces { get; private set; }

        public void Invalidar()
        {
            Veces++;
            visibles.Clear();
        }
    }

    private static AlcanceDatosServiceFalso Cartera(IReadOnlyList<Guid> centros, IReadOnlyList<Guid> clientes) =>
        new(tieneAccesoTotal: false, centroIdsVisibles: centros, clienteIdsVisibles: clientes);

    // Cada Centro nuevo recibe su plantilla con la aptitud médica como requisito que bloquea.
    private ContratoAcceso Contrato(Guid centro, Guid? tenantContratista = null)
    {
        var contrato = TenantDeEntidad.Fijar(
            ContratoAcceso.Crear(_cliente, centro, Guid.NewGuid(), new DateOnly(2026, 1, 1), null, null), _tenant);
        contrato.VincularTenantContratista(tenantContratista ?? _tenantContratista);
        _contratos.ListaContratos.Add(contrato);
        if (_plantillas.Plantillas.All(p => p.CentroId != centro))
        {
            var plantilla = PlantillaRequisitos.ParaCentro(centro);
            plantilla.AnadirRequisito(_aptitud, requisitoBase: null, new AtributosRequisito(OrigenRequisito.PropioTenant,
                ModoVigenciaRequisito.Fija, 12, null, true, null, DestinatarioRequisito.Todos, TiposContratacion.Todos, [],
                AmbitoDocumentoRequisito.GeneralTec));
            _plantillas.Plantillas.Add(plantilla);
        }

        return contrato;
    }

    // La aptitud médica no admite tolerancia (R-6): este requisito dura doce meses y tolera quince días.
    private void ExigirEntregaDeEpi(DateOnly emision)
    {
        var tipo = new TipoDocumento("Entrega de EPI", 12, aplicaVencimientoAutomatico: true, orden: 2,
            AmbitoAplicacion.Trabajador, sensibilidad: SensibilidadDocumental.DatosPersonales);
        tipo.EstablecerGrupo(GrupoTipoDocumento.InformacionYEpi);
        _tipos.ListaTiposDocumento.Add(tipo);
        _plantillas.Plantillas.Single(p => p.CentroId == _centro).AnadirRequisito(tipo, requisitoBase: null,
            new AtributosRequisito(OrigenRequisito.PropioTenant, ModoVigenciaRequisito.Fija, 12, 15, true, null,
                DestinatarioRequisito.Todos, TiposContratacion.Todos, [], AmbitoDocumentoRequisito.GeneralTec));
        _evidencias.Add(EvidenciaInbound.Registrar(
            new EvidenciaInbound.Procedencia(_contrato.Id, _tenantContratista, Guid.NewGuid(), Guid.NewGuid()), tipo.Id,
            new EvidenciaInbound.Sujeto(_pilar, "Pilar Sanjuán Aznar", "12345678Z"), emision, null, soloConclusionAptitud: false,
            null, new EvidenciaInbound.ArchivoCopiado($"{Guid.NewGuid():N}/copia.pdf", new string('b', 64)),
            Guid.NewGuid(), Ahora.UtcDateTime));
    }

    private void Dar(Guid trabajador, string nombre, ConclusionAptitud conclusion = ConclusionAptitud.Apto, ContratoAcceso? contrato = null,
        string documento = "12345678Z", DateTimeOffset? validada = null, Guid? tenantContratista = null,
        DateOnly? emision = null, DateOnly? vencimiento = null)
    {
        var tec = tenantContratista ?? _tenantContratista;
        contrato ??= _contrato;
        _evidencias.Add(EvidenciaInbound.Registrar(
            new EvidenciaInbound.Procedencia(contrato.Id, tec, Guid.NewGuid(), Guid.NewGuid()), _aptitud.Id,
            new EvidenciaInbound.Sujeto(trabajador, nombre, documento), emision ?? new DateOnly(2026, 9, 1), vencimiento, soloConclusionAptitud: true,
            conclusion, new EvidenciaInbound.ArchivoCopiado($"{Guid.NewGuid():N}/copia.pdf", new string('a', 64)),
            Guid.NewGuid(), (validada ?? Ahora).UtcDateTime));
        if (_contratos.AsignacionesIndividuales.All(a => a.ContratoAccesoId != contrato.Id || a.TrabajadorId != trabajador))
            _contratos.SembrarAsignacion(contrato, tec, trabajador);
    }

    /// <summary>Responde los nombres de cada contrato, como la lectura de la ficha: una Empresa no visible no aporta nombre.</summary>
    private sealed class MediadorDeNombres(ContratosAccesoQueryContextFalso contratos) : ISender
    {
        public List<object> Enviados { get; } = [];
        public bool EmpresasVisibles { get; set; } = true;
        public Dictionary<Guid, string> EmpresaPorContrato { get; } = [];

        public Task<TResponse> Send<TResponse>(IRequest<TResponse> request, CancellationToken cancellationToken = default)
        {
            Enviados.Add(request);
            var consulta = (ObtenerDatosDeFilasContratoAccesoQuery)(object)request;
            consulta.IncluirNombresDeParticipaciones.Should().BeTrue();
            IReadOnlyList<DatosFilaContratoAccesoDto> datos = contratos.ListaContratos.Where(c => consulta.ContratoIds.Contains(c.Id))
                .Select(c => new DatosFilaContratoAccesoDto(c.Id, null, null, "Centro", null)
                {
                    NombresPorParticipacion = EmpresasVisibles
                        ? c.Participaciones.ToDictionary(p => p.Id, _ => EmpresaPorContrato.GetValueOrDefault(c.Id, "Empresa contratista"))
                        : new Dictionary<Guid, string>()
                }).ToList();
            return Task.FromResult((TResponse)datos);
        }

        public Task Send<TRequest>(TRequest request, CancellationToken cancellationToken = default) where TRequest : IRequest =>
            throw new NotSupportedException();

        public Task<object?> Send(object request, CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public IAsyncEnumerable<TResponse> CreateStream<TResponse>(IStreamRequest<TResponse> request, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public IAsyncEnumerable<object?> CreateStream(object request, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
    }

    private sealed class EvidenciasFalsas(List<EvidenciaInbound> evidencias) : IEvidenciasInboundQueryContext
    {
        public int Consultas { get; private set; }

        public IQueryable<EvidenciaInbound> EvidenciasInbound
        {
            get
            {
                Consultas++;
                return new TestAsyncQueryable<EvidenciaInbound>(evidencias.AsQueryable());
            }
        }
    }

    private sealed class SinCapacidad : IAutorizacionInbound
    {
        public Task<bool> TieneAsync(CapacidadInbound capacidad, CancellationToken cancellationToken) => Task.FromResult(false);
    }

    private sealed class SoloLectura : IAutorizacionInbound
    {
        public Task<bool> TieneAsync(CapacidadInbound capacidad, CancellationToken cancellationToken) =>
            Task.FromResult(capacidad == CapacidadInbound.LeerInbound);
    }

    private sealed class TenantFijo(Guid? tenant) : ITenantActual
    {
        public Guid? TenantId { get; set; } = tenant;
    }

    private sealed class RelojFijo : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => Ahora;
    }
}
