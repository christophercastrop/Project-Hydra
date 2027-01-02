using CaeManager.Application.Common;
using CaeManager.Application.Inbound.Autorizacion;
using CaeManager.Application.Inbound.Comercial.Queries.LineaInboundVigente;
using CaeManager.Application.Inbound.ContratosAcceso.AptosHoy;
using CaeManager.Application.Inbound.ContratosAcceso.EvidenciasInbound;
using CaeManager.Application.Inbound.ContratosAcceso.Informes;
using CaeManager.Application.Inbound.ContratosAcceso.PendientesValidacion;
using CaeManager.Application.Tests.Clientes;
using CaeManager.Application.Tests.Documentos;
using CaeManager.Application.Tests.Inbound.Requisitos;
using CaeManager.Application.Tests.Integraciones;
using CaeManager.Application.Tests.Plantillas;
using CaeManager.Application.Tests.TiposDocumento;
using CaeManager.Domain.Centros;
using CaeManager.Domain.Common;
using CaeManager.Domain.Documentos;
using CaeManager.Domain.Empresas;
using CaeManager.Domain.Inbound.ConsentimientoLectura;
using CaeManager.Domain.Inbound.ContratosAcceso;
using CaeManager.Domain.Inbound.EvidenciasInbound;
using CaeManager.Domain.Inbound.PendientesValidacion;
using CaeManager.Domain.Inbound.Requisitos;
using CaeManager.Domain.Trabajadores;
using FluentAssertions;
using Microsoft.Extensions.Logging;
using Xunit;

namespace CaeManager.Application.Tests.Inbound.ContratosAcceso;

/// <summary>
/// Selector de la reclamación diaria de requisitos Inbound (IN-52a): pendientes (no al día o en tolerancia) y avisos a 30, 15 y
/// 7 días, por Empresa contratista. Qué es «al día» lo decide <c>ValoradorRequisitoInbound</c>; aquí se prueban la selección, la
/// agrupación y la autorización. Los datos son ficticios.
/// </summary>
public class ObtenerReclamacionRequisitosInboundTests
{
    // Miércoles 17/11/2026, 11:00 en Madrid (10:00 UTC).
    private static readonly DateTimeOffset Ahora = new(2026, 11, 17, 10, 0, 0, TimeSpan.Zero);
    private static readonly DateOnly Dia = new(2026, 11, 17);

    private readonly Guid _cliente = Guid.NewGuid();
    private readonly Guid _tenantContratista = Guid.NewGuid();
    private readonly Guid _usuario = Guid.NewGuid();
    private readonly Guid _tenantDeLaPrevia = Guid.NewGuid();
    private readonly ContratosAccesoQueryContextFalso _contratos = new();
    private readonly TiposDocumentoQueryContextFalso _tipos = new();
    private readonly PlantillaRequisitosRepositorioFalso _plantillas = new();
    private readonly PlantillasRequisitosQueryContextFalso _plantillasConsulta;
    private readonly CentrosQueryContextFalso _centros = new();
    private readonly EmpresasQueryContextFalso _empresas = new();
    private readonly List<EvidenciaInbound> _evidencias = [];
    private readonly List<PendienteValidacionInbound> _subidos = [];
    private readonly List<VeredictoInbound> _veredictos = [];
    private readonly RegistroQueCapturaTodo<ObtenerReclamacionRequisitosInboundQueryHandler> _registro = new();
    private readonly Centro _centro;
    private readonly Empresa _montajes = new("Montajes Moncayo S.L.");
    private readonly ContratoAcceso _contrato;
    private readonly PlantillaRequisitos _plantilla;
    private readonly TipoDocumento _seguro;
    private readonly TipoDocumento _formacion;
    private readonly RequisitoPlantilla _seguroDelCentro;

    public ObtenerReclamacionRequisitosInboundTests()
    {
        _plantillasConsulta = new PlantillasRequisitosQueryContextFalso(_plantillas);
        _centro = new Centro(_cliente, Guid.NewGuid(), "Planta Delta Norte");
        _centros.ListaCentros.Add(_centro);
        _empresas.ListaEmpresas.Add(_montajes);
        _contrato = Contrato(_centro.Id, _montajes.Id);

        _seguro = Tipo("Seguro de responsabilidad civil", AmbitoAplicacion.Empresa, GrupoTipoDocumento.SegurosYMutua);
        _formacion = Tipo("Carné de operador de plataforma elevadora", AmbitoAplicacion.Trabajador, GrupoTipoDocumento.HabilitacionesYOficios);
        _plantilla = PlantillaRequisitos.ParaCentro(_centro.Id);
        _seguroDelCentro = Requisito(_plantilla, _seguro, ModoVigenciaRequisito.LaPoneElDocumento, null);
        Requisito(_plantilla, _formacion, ModoVigenciaRequisito.Fija, 12, tolerancia: 15);
        _plantillas.Plantillas.Add(_plantilla);
    }

    [Theory]
    [InlineData(TratamientoRequisitosReingreso.Conservar)]
    [InlineData(TratamientoRequisitosReingreso.Rechazar)]
    [InlineData(TratamientoRequisitosReingreso.Limpiar)]
    public async Task Al_reincorporar_solo_conservar_admite_la_cola_y_la_validacion_anteriores(
        TratamientoRequisitosReingreso tratamiento)
    {
        var corte = Ahora.UtcDateTime.AddHours(-1);
        var pilar = Guid.NewGuid();
        Dar(pilar, "Pilar", _formacion, Dia.AddMonths(-1));
        _subidos.Add(PendienteValidacionInbound.Indexar(new(_contrato.Id, Guid.NewGuid()), null, _seguro.Id,
            corte.AddDays(-2), subidoEnUtc: corte.AddDays(-2)));
        var otroTec = Guid.NewGuid();
        var otra = AnadirParticipacion(otroTec, Dia.AddDays(-2));
        Dar(null, otra.RazonSocial, _seguro, Dia, venc: Dia.AddDays(90), tenantTecId: otroTec);
        _contrato.RetirarParticipacion(_montajes.Id, Dia.AddDays(-1), _usuario, corte.AddDays(-1));
        _contrato.AnadirParticipacion(_montajes.Id, Dia, tratamiento, _usuario, corte);

        var interactiva = await Pedir(Dia, modo: ModoAvisosVencimientoInbound.Proximos30Dias);
        if (tratamiento == TratamientoRequisitosReingreso.Conservar)
            interactiva.Comprobaciones.Should().BeEmpty();
        else
        {
            interactiva.Comprobaciones.Should().ContainSingle().Which.Should().Be(
                new ComprobacionDocumentalInboundDto(_centro.Id, _contrato.Id, _montajes.Id, 1, 1, 0, _montajes.RazonSocial));
            interactiva.EmpresasContratistas.SelectMany(e => e.Pendientes).Should().NotContain(p => p.TrabajadorOrigenId == pilar);
        }
        var reclamacion = await Consultar();
        if (tratamiento == TratamientoRequisitosReingreso.Conservar)
            reclamacion.EmpresasContratistas.Should().BeEmpty();
        else
        {
            var causa = tratamiento == TratamientoRequisitosReingreso.Rechazar
                ? CausaNoAptitudInbound.Rechazado : CausaNoAptitudInbound.PendienteDeSubir;
            var empresa = reclamacion.EmpresasContratistas.Should().ContainSingle().Which;
            empresa.EmpresaContratistaId.Should().Be(_montajes.Id);
            empresa.Pendientes.Should().HaveCount(2).And.OnlyContain(p => p.Causa == causa);
        }

        Subido(null, _seguro);
        Subido(pilar, _formacion);
        (await Consultar()).EmpresasContratistas.Should().BeEmpty();
    }

    [Fact]
    public async Task La_consulta_de_hoy_distingue_asignaciones_sin_evidencia_y_subidas_indexadas_sin_generar_reclamos()
    {
        var trabajador = Guid.NewGuid();
        _contratos.SembrarAsignacion(_contrato, _tenantContratista, trabajador);
        _contratos.SembrarAsignacion(_contrato, _tenantContratista, Guid.NewGuid(), EstadoAsignacionTrabajadorContrato.PendienteDeConfirmar);
        Dar(null, "Montajes", _seguro, Dia, venc: Dia.AddYears(1));
        const ModoAvisosVencimientoInbound modo = ModoAvisosVencimientoInbound.Proximos30Dias;
        var listado = await Pedir(Dia, modo: modo);
        listado.EmpresasContratistas.Should().BeEmpty();
        listado.Comprobaciones.Should().ContainSingle().Which.Should().Be(
            new ComprobacionDocumentalInboundDto(_centro.Id, _contrato.Id, _montajes.Id, 1, 1, 0, _montajes.RazonSocial));
        _subidos.Add(PendienteValidacionInbound.Indexar(new(_contrato.Id, Guid.NewGuid()), trabajador, _formacion.Id,
            Ahora.UtcDateTime.AddMinutes(-1)));
        var revisando = await Pedir(Dia, modo: modo);
        revisando.Comprobaciones.Should().ContainSingle().Which.Should().Be(
            new ComprobacionDocumentalInboundDto(_centro.Id, _contrato.Id, _montajes.Id, 1, 0, 1, _montajes.RazonSocial));
        revisando.EmpresasContratistas.Should().BeEmpty();
        listado.ComprobacionesPorReclamar.Should().ContainSingle();
        revisando.ComprobacionesPorReclamar.Should().BeEmpty("lo subido que espera veredicto no se reclama");
        (await Pedir(Dia.AddDays(1), modo: modo)).Comprobaciones.Should().BeEmpty();
        (await Consultar()).Comprobaciones.Should().BeEmpty();
        var visibles = new List<Guid> { _centro.Id };
        var handler = CrearHandler(new MediatorFalso { Respuesta = true },
            alcance: new AlcanceDatosServiceFalso(tieneAccesoTotal: false, clienteIdsVisibles: [_cliente],
                centroIdsVisibles: visibles, centroIdsParaGestion: visibles), invalidador: new RetirarCartera(visibles));
        (await handler.Handle(new(Dia, modo), default)).Should().BeEquivalentTo(ReclamacionRequisitosInboundDto.Vacio);
    }

    [Fact]
    public async Task Los_recuentos_sin_evidencia_siguen_la_cartera_y_no_nombran_una_Empresa_contratista_no_legible()
    {
        _contratos.SembrarAsignacion(_contrato, _tenantContratista, Guid.NewGuid());
        const ModoAvisosVencimientoInbound modo = ModoAvisosVencimientoInbound.Proximos30Dias;

        var sinEmpresa = await Pedir(Dia, modo: modo, alcance: new AlcanceDatosServiceFalso(tieneAccesoTotal: false,
            clienteIdsVisibles: [_cliente], centroIdsVisibles: [_centro.Id], empresaIdsVisibles: []));
        sinEmpresa.Comprobaciones.Should().ContainSingle().Which.EmpresaContratista.Should().BeNull();

        var otroCentro = await Pedir(Dia, modo: modo, alcance: new AlcanceDatosServiceFalso(tieneAccesoTotal: false,
            clienteIdsVisibles: [_cliente], centroIdsVisibles: [Guid.NewGuid()], empresaIdsVisibles: [_montajes.Id]));
        otroCentro.Comprobaciones.Should().BeEmpty();

        var otroCliente = await Pedir(Dia, modo: modo, alcance: new AlcanceDatosServiceFalso(tieneAccesoTotal: false,
            clienteIdsVisibles: [Guid.NewGuid()], centroIdsVisibles: [_centro.Id], empresaIdsVisibles: [_montajes.Id]));
        otroCliente.Comprobaciones.Should().BeEmpty();
    }

    [Fact]
    public async Task El_recuento_sin_vinculo_no_sobrevive_a_perder_el_Cliente_empresarial_aunque_el_Centro_siga_visible()
    {
        _contrato.AnadirParticipacion(Guid.NewGuid(), Dia);
        var cartera = new List<Guid> { _cliente };
        var alcance = new AlcanceDatosServiceFalso(tieneAccesoTotal: false, clienteIdsVisibles: cartera,
            centroIdsVisibles: [_centro.Id], empresaIdsVisibles: [_montajes.Id]);
        (await Consultar(alcance: alcance)).ParticipacionesSinValorar.Should().Be(1);
        var handler = CrearHandler(new MediatorFalso { Respuesta = true }, alcance: alcance, invalidador: new RetirarCartera(cartera));
        (await handler.Handle(new(Dia), default)).Should().BeEquivalentTo(ReclamacionRequisitosInboundDto.Vacio);
    }

    [Fact]
    public async Task Solo_se_reclama_en_el_contrato_con_asignacion_confirmada_y_vigente()
    {
        var otro = Contrato(_centro.Id, _montajes.Id);
        var lecturas = 0;
        _contratos.AlLeerAsignaciones = _ => lecturas++;
        var pilar = Guid.NewGuid();
        foreach (var contrato in new[] { _contrato, otro })
            Dar(pilar, "Pilar", _formacion, Dia, contrato)
                .Rechazar(CausaRechazoEvidenciaInbound.Ilegible, "Escaneo ilegible", _usuario, Ahora.UtcDateTime);
        _contratos.SembrarAsignacion(_contrato, _tenantContratista, pilar).Retirar(_usuario, Ahora.UtcDateTime);
        foreach (var estado in new[] { EstadoAsignacionTrabajadorContrato.PendienteDeConfirmar, EstadoAsignacionTrabajadorContrato.Rechazada })
        {
            var trabajador = Guid.NewGuid();
            _contratos.SembrarAsignacion(_contrato, _tenantContratista, trabajador, estado);
            Dar(trabajador, "Ana", _formacion, Dia.AddYears(-2));
        }

        var empresa = (await Consultar()).EmpresasContratistas.Single();

        empresa.Pendientes.Count(p => p.TrabajadorOrigenId is null).Should().Be(2);
        var pendiente = empresa.Pendientes.Where(p => p.TrabajadorOrigenId is not null).Should().ContainSingle().Subject;
        pendiente.TrabajadorOrigenId.Should().Be(pilar);
        pendiente.ContratoAccesoId.Should().Be(otro.Id);
        lecturas.Should().Be(1);

        _contratos.SembrarAsignacion(_contrato, _tenantContratista, pilar);
        (await Consultar()).EmpresasContratistas.Single().Pendientes.Where(p => p.TrabajadorOrigenId == pilar)
            .Select(p => p.ContratoAccesoId).Should().BeEquivalentTo(new[] { _contrato.Id, otro.Id });
    }

    [Fact]
    public async Task Sin_linea_Inbound_vigente_la_reclamacion_no_devuelve_ni_siquiera_el_seguro_de_Empresa_pendiente()
    {
        using var reloj = DiaDeNegocio.FijarRelojEnEsteFlujo(new RelojFijo(Ahora));
        var mediador = new MediatorFalso { Respuesta = false };

        var resultado = await CrearHandler(mediador).Handle(new ObtenerReclamacionRequisitosInboundQuery(), CancellationToken.None);

        resultado.Should().BeNull();
        mediador.Enviados.Should().ContainSingle().Which.Should().BeOfType<LineaInboundVigenteQuery>();
    }

    [Fact]
    public async Task Si_falla_la_lectura_de_asignaciones_no_se_devuelve_una_reclamacion_parcial()
    {
        Dar(Guid.NewGuid(), "Pilar", _formacion, Dia.AddYears(-2));
        _contratos.AlLeerAsignaciones = _ => throw new InvalidOperationException("Fallo de lectura de asignaciones");

        await FluentActions.Awaiting(() => Consultar()).Should().ThrowAsync<InvalidOperationException>()
            .WithMessage("Fallo de lectura de asignaciones");
    }

    [Fact]
    public async Task Un_requisito_obligatorio_sin_documento_validado_sale_en_pendientes_con_su_causa()
    {
        // Un documento subido y aún sin validar no existe como evidencia: solo se registra lo que valida el Gestor CAE.
        Dar(Guid.NewGuid(), "Pilar Sanjuán Aznar", _formacion, new DateOnly(2026, 6, 1));

        var empresa = (await Consultar()).EmpresasContratistas.Should().ContainSingle().Subject;

        empresa.Avisos.Should().BeEmpty();
        var seguro = empresa.Pendientes.Single(p => p.Sujeto == SujetoDelRequisitoInbound.EmpresaContratista);
        seguro.Requisito.Should().Be("Seguro de responsabilidad civil");
        seguro.Causa.Should().Be(CausaNoAptitudInbound.SinDocumentoValidado);
        seguro.EnTolerancia.Should().BeFalse();
        seguro.ContratoAccesoId.Should().Be(_contrato.Id);
        seguro.CentroId.Should().Be(_centro.Id);
        empresa.Pendientes.Should().ContainSingle("la formación de Pilar está validada y vigente");
    }

    [Fact]
    public async Task Una_evidencia_rechazada_sale_en_pendientes_con_el_nombre_del_Trabajador()
    {
        var ivan = Guid.NewGuid();
        Dar(ivan, "Iván Bescós Lacasa", _formacion, new DateOnly(2026, 6, 1))
            .Rechazar(CausaRechazoEvidenciaInbound.Ilegible, "Escaneo ilegible", _usuario, Ahora.UtcDateTime);
        Dar(null, "Montajes Moncayo S.L.", _seguro, new DateOnly(2026, 1, 1), venc: new DateOnly(2027, 1, 1));

        var pendiente = (await Consultar()).EmpresasContratistas.Single().Pendientes.Should().ContainSingle().Subject;

        pendiente.TrabajadorOrigenId.Should().Be(ivan);
        pendiente.Trabajador.Should().Be("Iván Bescós Lacasa");
        pendiente.Sujeto.Should().Be(SujetoDelRequisitoInbound.Trabajador);
    }

    [Theory]
    [InlineData(30, OlaAvisoVencimientoInbound.Dias30)]
    [InlineData(15, OlaAvisoVencimientoInbound.Dias15)]
    [InlineData(7, OlaAvisoVencimientoInbound.Dias7)]
    public async Task Un_requisito_al_dia_que_vence_a_30_15_o_7_dias_sale_con_su_ola(int dias, OlaAvisoVencimientoInbound ola)
    {
        Dar(null, "Montajes Moncayo S.L.", _seguro, new DateOnly(2026, 1, 1), venc: Dia.AddDays(dias));
        Dar(Guid.NewGuid(), "Pilar Sanjuán Aznar", _formacion, new DateOnly(2026, 6, 1));

        var empresa = (await Consultar()).EmpresasContratistas.Should().ContainSingle().Subject;

        empresa.Pendientes.Should().BeEmpty("está al día");
        var aviso = empresa.Avisos.Should().ContainSingle().Subject;
        aviso.Ola.Should().Be(ola);
        aviso.Vencimiento.Should().Be(Dia.AddDays(dias));
        aviso.Requisito.Should().Be("Seguro de responsabilidad civil");
    }

    [Theory]
    [InlineData(31)]
    [InlineData(29)]
    [InlineData(16)]
    [InlineData(14)]
    [InlineData(8)]
    [InlineData(6)]
    [InlineData(0)]
    public async Task Un_requisito_al_dia_que_no_vence_exactamente_a_30_15_o_7_dias_no_sale(int dias)
    {
        Dar(null, "Montajes Moncayo S.L.", _seguro, new DateOnly(2026, 1, 1), venc: Dia.AddDays(dias));
        Dar(Guid.NewGuid(), "Pilar Sanjuán Aznar", _formacion, new DateOnly(2026, 6, 1));

        (await Consultar()).Should().BeEquivalentTo(ReclamacionRequisitosInboundDto.Vacio);
    }

    [Fact]
    public async Task Un_requisito_en_tolerancia_sale_en_pendientes_marcado_y_no_en_avisos()
    {
        // La formación venció el 10/11/2026: dentro de los 15 días de tolerancia el gate lo deja pasar, pero está vencido.
        Dar(Guid.NewGuid(), "Pilar Sanjuán Aznar", _formacion, new DateOnly(2025, 11, 10));
        Dar(null, "Montajes Moncayo S.L.", _seguro, new DateOnly(2026, 1, 1), venc: new DateOnly(2027, 1, 1));

        var empresa = (await Consultar()).EmpresasContratistas.Single();

        empresa.Avisos.Should().BeEmpty();
        var pendiente = empresa.Pendientes.Should().ContainSingle().Subject;
        pendiente.EnTolerancia.Should().BeTrue();
        pendiente.Vencimiento.Should().Be(new DateOnly(2026, 11, 10));
        pendiente.Causa.Should().BeNull();
    }

    [Fact]
    public async Task Un_requisito_opcional_no_sale_ni_sin_documento_ni_a_punto_de_vencer()
    {
        var curso = Tipo("Curso de orden y limpieza", AmbitoAplicacion.Trabajador, GrupoTipoDocumento.HabilitacionesYOficios);
        Requisito(_plantilla, curso, ModoVigenciaRequisito.LaPoneElDocumento, null, bloquea: false);
        var cartel = Tipo("Cartel de obra", AmbitoAplicacion.Empresa, GrupoTipoDocumento.SegurosYMutua);
        Requisito(_plantilla, cartel, ModoVigenciaRequisito.LaPoneElDocumento, null, bloquea: false);
        Dar(null, "Montajes Moncayo S.L.", _seguro, new DateOnly(2026, 1, 1), venc: new DateOnly(2027, 1, 1));
        Dar(Guid.NewGuid(), "Pilar Sanjuán Aznar", _formacion, new DateOnly(2026, 6, 1));
        Dar(null, "Montajes Moncayo S.L.", cartel, new DateOnly(2026, 1, 1), venc: Dia.AddDays(30));

        (await Consultar()).Should().BeEquivalentTo(ReclamacionRequisitosInboundDto.Vacio);
    }

    [Fact]
    public async Task Un_requisito_que_revela_salud_no_dice_la_causa()
    {
        var aptitud = Tipo("Certificado de aptitud médica", AmbitoAplicacion.Trabajador, GrupoTipoDocumento.VigilanciaDeLaSalud,
            SensibilidadDocumental.CategoriaEspecialSalud);
        aptitud.EstablecerSoloConclusionAptitud(true);
        Requisito(_plantilla, aptitud, ModoVigenciaRequisito.Fija, 12);
        var t = Guid.NewGuid();
        Dar(t, "Pilar Sanjuán Aznar", _formacion, new DateOnly(2026, 6, 1));
        Dar(t, "Pilar Sanjuán Aznar", aptitud, new DateOnly(2026, 9, 1), conclusion: ConclusionAptitud.NoApto);
        Dar(null, "Montajes Moncayo S.L.", _seguro, new DateOnly(2026, 1, 1), venc: new DateOnly(2027, 1, 1));

        var pendiente = (await Consultar()).EmpresasContratistas.Single().Pendientes.Should().ContainSingle().Subject;

        pendiente.Requisito.Should().Be("Certificado de aptitud médica");
        pendiente.Causa.Should().BeNull("no se dice por qué un certificado de aptitud no acredita");
    }

    /// <summary>
    /// La lectura del Inicio del Cliente empresarial con el resultado escrito a mano: una versión relevada, un rechazo, una
    /// tolerancia, un certificado que vence pronto y un «No apto» de otro contrato del Centro. Cada fila depende de un dato
    /// distinto de la evidencia, así que ninguno puede faltar en lo que se carga.
    /// </summary>
    [Fact]
    public async Task El_rango_de_30_dias_de_un_Centro_con_historial_da_exactamente_estas_filas()
    {
        var aptitud = Tipo("Certificado de aptitud médica", AmbitoAplicacion.Trabajador, GrupoTipoDocumento.VigilanciaDeLaSalud,
            SensibilidadDocumental.CategoriaEspecialSalud);
        aptitud.EstablecerSoloConclusionAptitud(true);
        Requisito(_plantilla, aptitud, ModoVigenciaRequisito.Fija, 12);
        var suspendido = Contrato(_centro.Id, _montajes.Id);
        suspendido.Suspender();

        // Sin la cadena de versiones contaría la póliza anterior, que vence en 2027, y no habría aviso.
        var anterior = Dar(null, "Montajes Moncayo S.L.", _seguro, new DateOnly(2026, 1, 1), venc: new DateOnly(2027, 6, 1));
        _evidencias.Add(EvidenciaInbound.Registrar(
            new EvidenciaInbound.Procedencia(_contrato.Id, _tenantContratista, Guid.NewGuid(), Guid.NewGuid()), _seguro.Id,
            new EvidenciaInbound.Sujeto(null, "Montajes Moncayo S.L.", null), new DateOnly(2026, 11, 1), new DateOnly(2026, 12, 7),
            soloConclusionAptitud: false, conclusion: null,
            new EvidenciaInbound.ArchivoCopiado($"{Guid.NewGuid():N}/copia.pdf", new string('b', 64)),
            _usuario, Ahora.UtcDateTime, evidenciaAnteriorId: anterior.Id));
        var (ana, luis, pilar) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        Dar(ana, "Ana Ruiz", _formacion, new DateOnly(2026, 6, 1))
            .Rechazar(CausaRechazoEvidenciaInbound.Ilegible, "Escaneo ilegible", _usuario, Ahora.UtcDateTime);
        Dar(ana, "Ana Ruiz", aptitud, new DateOnly(2026, 9, 1), conclusion: ConclusionAptitud.Apto);
        Dar(luis, "Luis Gil", _formacion, new DateOnly(2025, 11, 10));
        Dar(luis, "Luis Gil", aptitud, new DateOnly(2025, 12, 1), conclusion: ConclusionAptitud.Apto);
        Dar(pilar, "Pilar Sanjuán", _formacion, new DateOnly(2026, 6, 1));
        Dar(pilar, "Pilar Sanjuán", aptitud, new DateOnly(2026, 9, 1), conclusion: ConclusionAptitud.Apto);
        Dar(pilar, "Pilar Sanjuán", aptitud, new DateOnly(2026, 10, 1), suspendido, conclusion: ConclusionAptitud.NoApto);

        var reclamacion = await Pedir(Dia, modo: ModoAvisosVencimientoInbound.Proximos30Dias);

        reclamacion.Comprobaciones.Should().BeEmpty();
        reclamacion.ParticipacionesSinValorar.Should().Be(0);
        var empresa = reclamacion.EmpresasContratistas.Should().ContainSingle().Which;
        empresa.EmpresaContratistaId.Should().Be(_montajes.Id);
        empresa.Pendientes.Should().BeEquivalentTo(new RequisitoPendienteDto[]
        {
            new(_contrato.Id, _centro.Id, _formacion.Id, "Carné de operador de plataforma elevadora",
                SujetoDelRequisitoInbound.Trabajador, ana, "Ana Ruiz", false, CausaNoAptitudInbound.SinDocumentoValidado, null),
            new(_contrato.Id, _centro.Id, _formacion.Id, "Carné de operador de plataforma elevadora",
                SujetoDelRequisitoInbound.Trabajador, luis, "Luis Gil", true, null, new DateOnly(2026, 11, 10)),
            new(_contrato.Id, _centro.Id, aptitud.Id, "Certificado de aptitud médica",
                SujetoDelRequisitoInbound.Trabajador, pilar, "Pilar Sanjuán", false, null, null),
        });
        empresa.Avisos.Should().BeEquivalentTo(new AvisoVencimientoDto[]
        {
            new(_contrato.Id, _centro.Id, aptitud.Id, "Certificado de aptitud médica",
                SujetoDelRequisitoInbound.Trabajador, luis, "Luis Gil", null, null),
            new(_contrato.Id, _centro.Id, _seguro.Id, "Seguro de responsabilidad civil",
                SujetoDelRequisitoInbound.EmpresaContratista, null, null, null, new DateOnly(2026, 12, 7)),
        });
    }

    [Fact]
    public async Task Un_certificado_de_aptitud_vencido_no_dice_ni_la_causa_ni_el_vencimiento()
    {
        // Sin tolerancia (R-6): vencido el 01/01/2026 es indistinguible, para quien recibe el DTO, de no tener documento.
        var aptitud = Tipo("Certificado de aptitud médica", AmbitoAplicacion.Trabajador, GrupoTipoDocumento.VigilanciaDeLaSalud,
            SensibilidadDocumental.CategoriaEspecialSalud);
        aptitud.EstablecerSoloConclusionAptitud(true);
        Requisito(_plantilla, aptitud, ModoVigenciaRequisito.Fija, 12);
        var t = Guid.NewGuid();
        Dar(t, "Pilar Sanjuán Aznar", _formacion, new DateOnly(2026, 6, 1));
        Dar(t, "Pilar Sanjuán Aznar", aptitud, new DateOnly(2025, 1, 1), conclusion: ConclusionAptitud.Apto);
        Dar(null, "Montajes Moncayo S.L.", _seguro, new DateOnly(2026, 1, 1), venc: new DateOnly(2027, 1, 1));

        var pendiente = (await Consultar()).EmpresasContratistas.Single().Pendientes.Should().ContainSingle().Subject;

        pendiente.Requisito.Should().Be("Certificado de aptitud médica");
        pendiente.Causa.Should().BeNull();
        pendiente.Vencimiento.Should().BeNull("la fecha delataría que está vencido y no que no acredita");
        pendiente.EnTolerancia.Should().BeFalse();
    }

    [Fact]
    public async Task Se_agrupa_por_Empresa_contratista_con_pendientes_y_avisos_de_cada_una()
    {
        var cimentaciones = new Empresa("Cimentaciones Cinca S.A.");
        _empresas.ListaEmpresas.Add(cimentaciones);
        // Más antiguo que el de Montajes: el universo lo valora después, así que el orden alfabético lo fija el selector.
        var contrato2 = Contrato(_centro.Id, cimentaciones.Id, inicio: new DateOnly(2025, 6, 1));
        // Montajes: seguro que vence a 15 días (aviso); sus Trabajadores no tienen evidencia, así que no hay pendientes.
        Dar(null, "Montajes Moncayo S.L.", _seguro, new DateOnly(2026, 1, 1), venc: Dia.AddDays(15));
        // Cimentaciones: seguro validado que vence a 30 días (aviso). Ninguna tiene Trabajadores con evidencia.
        Dar(null, "Cimentaciones Cinca S.A.", _seguro, new DateOnly(2026, 1, 1), venc: Dia.AddDays(30), contrato: contrato2);

        var resultado = await Consultar();

        resultado.EmpresasContratistas.Select(e => e.EmpresaContratista).Should().Equal("Cimentaciones Cinca S.A.", "Montajes Moncayo S.L.");
        var montajes = resultado.EmpresasContratistas.Single(e => e.EmpresaContratistaId == _montajes.Id);
        montajes.Avisos.Should().ContainSingle().Which.Ola.Should().Be(OlaAvisoVencimientoInbound.Dias15);
        montajes.Pendientes.Should().BeEmpty("sin Trabajadores con evidencia no hay requisitos de Trabajador que valorar");
        var cinca = resultado.EmpresasContratistas.Single(e => e.EmpresaContratistaId == cimentaciones.Id);
        cinca.Avisos.Should().ContainSingle().Which.Ola.Should().Be(OlaAvisoVencimientoInbound.Dias30);
        cinca.Pendientes.Should().BeEmpty();
    }

    [Fact]
    public async Task Cada_Participacion_del_mismo_contrato_reclama_solo_sus_Trabajadores_y_su_seguro()
    {
        var otroTec = Guid.NewGuid();
        var cinca = AnadirParticipacion(otroTec);
        var pilar = Guid.NewGuid();
        var ivan = Guid.NewGuid();
        Dar(pilar, "Pilar", _formacion, Dia.AddYears(-2));
        Dar(ivan, "Iván", _formacion, Dia.AddYears(-2), tenantTecId: otroTec);
        Dar(null, cinca.RazonSocial, _seguro, Dia, venc: Dia.AddDays(15), tenantTecId: otroTec);

        var empresas = (await Consultar()).EmpresasContratistas;

        empresas.Should().HaveCount(2);
        var primera = empresas.Single(e => e.EmpresaContratistaId == _montajes.Id);
        primera.Avisos.Should().BeEmpty();
        primera.Pendientes.Should().HaveCount(2);
        primera.Pendientes.Single(p => p.TipoDocumentoId == _seguro.Id).TrabajadorOrigenId.Should().BeNull();
        var dePilar = primera.Pendientes.Single(p => p.TrabajadorOrigenId == pilar);
        dePilar.Trabajador.Should().Be("Pilar");
        var segunda = empresas.Single(e => e.EmpresaContratistaId == cinca.Id);
        segunda.EmpresaContratista.Should().Be(cinca.RazonSocial);
        var deIvan = segunda.Pendientes.Should().ContainSingle().Which;
        deIvan.TrabajadorOrigenId.Should().Be(ivan);
        deIvan.Trabajador.Should().Be("Iván");
        var aviso = segunda.Avisos.Should().ContainSingle().Which;
        aviso.TipoDocumentoId.Should().Be(_seguro.Id);
        aviso.ContratoAccesoId.Should().Be(_contrato.Id);
        aviso.CentroId.Should().Be(_centro.Id);
        aviso.Ola.Should().Be(OlaAvisoVencimientoInbound.Dias15);
    }

    [Fact]
    public async Task La_Participacion_sin_evidencias_no_hereda_el_seguro_ni_los_Trabajadores_de_la_retirada_hoy()
    {
        Dar(null, _montajes.RazonSocial, _seguro, Dia, venc: Dia.AddDays(7));
        Dar(Guid.NewGuid(), "Pilar", _formacion, Dia.AddYears(-2));
        var cinca = AnadirParticipacion(Guid.NewGuid());
        _contrato.RetirarParticipacion(_montajes.Id, Dia, _usuario, Ahora.UtcDateTime);

        var empresa = (await Consultar()).EmpresasContratistas.Should().ContainSingle().Which;

        empresa.EmpresaContratistaId.Should().Be(cinca.Id);
        empresa.Avisos.Should().BeEmpty();
        var pendiente = empresa.Pendientes.Should().ContainSingle().Which;
        pendiente.TipoDocumentoId.Should().Be(_seguro.Id);
        pendiente.Causa.Should().Be(CausaNoAptitudInbound.SinDocumentoValidado);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Una_Participacion_futura_o_anulada_no_acredita_el_seguro_de_la_vigente(bool anulada)
    {
        var otroTec = Guid.NewGuid();
        var cinca = AnadirParticipacion(otroTec, Dia.AddDays(1));
        if (anulada)
            _contrato.AnularParticipacion(cinca.Id, _usuario, Ahora.UtcDateTime);
        Dar(null, cinca.RazonSocial, _seguro, Dia, venc: Dia.AddMonths(2), tenantTecId: otroTec);

        var resultado = await Pedir(anulada ? Dia.AddDays(1) : Dia);

        var empresa = resultado.EmpresasContratistas.Should().ContainSingle().Which;
        empresa.EmpresaContratistaId.Should().Be(_montajes.Id);
        empresa.Pendientes.Should().ContainSingle().Which.TipoDocumentoId.Should().Be(_seguro.Id);
    }

    [Fact]
    public async Task El_Centro_se_selecciona_por_la_Participacion_aunque_falte_el_vinculo_del_contrato()
    {
        typeof(ContratoAcceso).GetProperty(nameof(ContratoAcceso.TenantContratistaId))!.SetValue(_contrato, null);

        var empresa = (await Consultar()).EmpresasContratistas.Should().ContainSingle().Which;

        empresa.EmpresaContratistaId.Should().Be(_montajes.Id);
        empresa.Pendientes.Should().ContainSingle().Which.ContratoAccesoId.Should().Be(_contrato.Id);
    }

    [Fact]
    public async Task Con_la_primera_Empresa_contratista_al_dia_y_la_segunda_sin_vinculo_queda_una_Participacion_sin_valorar()
    {
        Dar(null, _montajes.RazonSocial, _seguro, Dia, venc: Dia.AddMonths(2));
        _contrato.AnadirParticipacion(Guid.NewGuid(), Dia);
        _contrato.AnadirParticipacion(Guid.NewGuid(), Dia.AddDays(1));

        var resultado = await Pedir(Dia, modo: ModoAvisosVencimientoInbound.Proximos30Dias);

        resultado.EmpresasContratistas.Should().BeEmpty();
        resultado.ParticipacionesSinValorar.Should().Be(1, "la Participación futura aún no cuenta");
    }

    [Fact]
    public async Task Los_vinculos_ausentes_se_cuentan_por_Participacion_y_se_registran_una_sola_vez_en_todo_el_lote()
    {
        _contrato.AnadirParticipacion(Guid.NewGuid(), Dia);
        _contrato.AnadirParticipacion(Guid.NewGuid(), Dia);
        Contrato(_centro.Id, _montajes.Id).AnadirParticipacion(Guid.NewGuid(), Dia);

        var resultado = await Consultar();

        resultado.EmpresasContratistas.Should().ContainSingle().Which.Pendientes.Should().HaveCount(2);
        resultado.ParticipacionesSinValorar.Should().Be(3);
        _registro.Entradas.Should().ContainSingle(e => e.Nivel == LogLevel.Warning).Which.Contenido.Should()
            .Contain("vínculo ausente").And.Contain("ParticipacionesSinVinculo=3");
    }

    [Theory]
    [InlineData(false, "vínculo ausente")]
    [InlineData(true, "vínculo ambiguo")]
    public async Task Sin_vinculo_unico_se_avisa_sin_atribuir_la_reclamacion(bool ambiguo, string motivo)
    {
        if (ambiguo)
            AnadirParticipacion(_tenantContratista);
        else
            typeof(ParticipacionContratoAcceso).GetProperty(nameof(ParticipacionContratoAcceso.TenantContratistaId))!
                .SetValue(_contrato.Participaciones.Single(), null);
        Dar(null, _montajes.RazonSocial, _seguro, Dia, venc: Dia.AddDays(7));

        var resultado = await Consultar();

        resultado.EmpresasContratistas.Should().BeEmpty();
        resultado.ParticipacionesSinValorar.Should().Be(ambiguo ? 2 : 1);
        _registro.Entradas.Should().ContainSingle(e => e.Nivel == LogLevel.Warning).Which.Contenido.Should()
            .Contain(motivo).And.NotContain(_montajes.RazonSocial);
    }

    [Fact]
    public async Task Una_evidencia_sin_Participacion_de_origen_se_advierte_y_no_acredita_el_seguro()
    {
        Dar(null, "Empresa ajena", _seguro, Dia, venc: Dia.AddDays(7), tenantTecId: Guid.NewGuid());

        var empresa = (await Consultar()).EmpresasContratistas.Should().ContainSingle().Which;

        empresa.EmpresaContratistaId.Should().Be(_montajes.Id);
        empresa.Avisos.Should().BeEmpty();
        empresa.Pendientes.Should().ContainSingle().Which.TipoDocumentoId.Should().Be(_seguro.Id);
        _registro.Entradas.Should().ContainSingle(e => e.Nivel == LogLevel.Warning).Which.Contenido.Should()
            .Contain("sin vínculo de procedencia").And.Contain($"ContratoId={_contrato.Id}").And.NotContain("Empresa ajena");
    }

    [Fact]
    public async Task Sin_Dia_la_peticion_usa_el_dia_de_negocio_de_hoy()
    {
        Dar(null, "Montajes Moncayo S.L.", _seguro, new DateOnly(2026, 1, 1), venc: Dia.AddDays(7));
        Dar(Guid.NewGuid(), "Pilar Sanjuán Aznar", _formacion, new DateOnly(2026, 6, 1));

        var hoy = await Pedir(null);
        var otroDia = await Pedir(Dia.AddDays(1));

        hoy.EmpresasContratistas.Single().Avisos.Single().Ola.Should().Be(OlaAvisoVencimientoInbound.Dias7);
        otroDia.EmpresasContratistas.Should().BeEmpty("a un día del vencimiento ya son 6 días y no toca ola");
    }

    [Fact]
    public async Task La_peticion_no_lleva_ninguna_coordenada_de_Tenant_ni_de_Centro()
    {
        typeof(ObtenerReclamacionRequisitosInboundQuery).GetProperties()
            .Where(p => p.Name != "EqualityContract").Select(p => p.Name).Should().Equal("Dia", "Modo");
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(20)]
    [InlineData(29)]
    [InlineData(30)]
    public async Task Con_el_rango_de_30_dias_sale_todo_lo_que_vence_desde_hoy_hasta_30_dias_sin_ola(int dias)
    {
        Dar(null, "Montajes Moncayo S.L.", _seguro, new DateOnly(2026, 1, 1), venc: Dia.AddDays(dias));
        Dar(Guid.NewGuid(), "Pilar Sanjuán Aznar", _formacion, new DateOnly(2026, 6, 1));

        var aviso = (await Pedir(Dia, modo: ModoAvisosVencimientoInbound.Proximos30Dias))
            .EmpresasContratistas.Should().ContainSingle().Subject.Avisos.Should().ContainSingle().Subject;

        aviso.Vencimiento.Should().Be(Dia.AddDays(dias));
        aviso.Ola.Should().BeNull("el rango no es una ola del reclamo diario");
    }

    [Fact]
    public async Task Un_vencimiento_a_20_dias_sale_en_el_rango_y_no_en_las_olas_del_dia()
    {
        Dar(null, "Montajes Moncayo S.L.", _seguro, new DateOnly(2026, 1, 1), venc: Dia.AddDays(20));
        Dar(Guid.NewGuid(), "Pilar Sanjuán Aznar", _formacion, new DateOnly(2026, 6, 1));

        var rango = await Pedir(Dia, modo: ModoAvisosVencimientoInbound.Proximos30Dias);
        var olas = await Pedir(Dia, modo: ModoAvisosVencimientoInbound.OlasDelDia);

        rango.EmpresasContratistas.Single().Avisos.Should().ContainSingle().Which.Vencimiento.Should().Be(Dia.AddDays(20));
        olas.Should().BeEquivalentTo(ReclamacionRequisitosInboundDto.Vacio, "a 20 días no toca ola");
    }

    [Fact]
    public async Task Con_el_rango_de_30_dias_no_sale_lo_que_vence_a_31_dias()
    {
        Dar(null, "Montajes Moncayo S.L.", _seguro, new DateOnly(2026, 1, 1), venc: Dia.AddDays(31));
        Dar(Guid.NewGuid(), "Pilar Sanjuán Aznar", _formacion, new DateOnly(2026, 6, 1));

        (await Pedir(Dia, modo: ModoAvisosVencimientoInbound.Proximos30Dias))
            .Should().BeEquivalentTo(ReclamacionRequisitosInboundDto.Vacio);
    }

    [Fact]
    public async Task El_rango_no_cambia_los_pendientes()
    {
        var ivan = Guid.NewGuid();
        Dar(ivan, "Iván Bescós Lacasa", _formacion, new DateOnly(2026, 6, 1))
            .Rechazar(CausaRechazoEvidenciaInbound.Ilegible, "Escaneo ilegible", _usuario, Ahora.UtcDateTime);

        var olas = await Pedir(Dia, modo: ModoAvisosVencimientoInbound.OlasDelDia);
        var rango = await Pedir(Dia, modo: ModoAvisosVencimientoInbound.Proximos30Dias);

        rango.Should().BeEquivalentTo(olas, "los dos modos comparten universo y pendientes");
        rango.EmpresasContratistas.Single().Pendientes.Should().HaveCount(2, "el seguro sin documento y la formación rechazada");
    }

    [Theory]
    [InlineData(ModoAvisosVencimientoInbound.OlasDelDia, 7)]
    [InlineData(ModoAvisosVencimientoInbound.Proximos30Dias, 20)]
    public async Task Un_aviso_de_un_tipo_que_revela_salud_no_lleva_ni_el_vencimiento_ni_la_ola(ModoAvisosVencimientoInbound modo, int dias)
    {
        var aptitud = Tipo("Certificado de aptitud médica", AmbitoAplicacion.Trabajador, GrupoTipoDocumento.VigilanciaDeLaSalud,
            SensibilidadDocumental.CategoriaEspecialSalud);
        aptitud.EstablecerSoloConclusionAptitud(true);
        Requisito(_plantilla, aptitud, ModoVigenciaRequisito.Fija, 12);
        var t = Guid.NewGuid();
        Dar(t, "Pilar Sanjuán Aznar", _formacion, new DateOnly(2026, 6, 1));
        // Vigencia fija de 12 meses: vence justo `dias` días después del día pedido.
        Dar(t, "Pilar Sanjuán Aznar", aptitud, Dia.AddDays(dias).AddMonths(-12), conclusion: ConclusionAptitud.Apto);
        Dar(null, "Montajes Moncayo S.L.", _seguro, new DateOnly(2026, 1, 1), venc: new DateOnly(2027, 1, 1));

        var empresa = (await Pedir(Dia, modo: modo)).EmpresasContratistas.Should().ContainSingle().Subject;

        empresa.Pendientes.Should().BeEmpty("el certificado está al día");
        var aviso = empresa.Avisos.Should().ContainSingle().Subject;
        aviso.Requisito.Should().Be("Certificado de aptitud médica");
        aviso.Vencimiento.Should().BeNull("la fecha de un tipo que revela salud no sale del selector");
        aviso.Ola.Should().BeNull("la ola, con el día, da la fecha");
    }

    [Theory]
    [InlineData(ModoAvisosVencimientoInbound.OlasDelDia, 15)]
    [InlineData(ModoAvisosVencimientoInbound.Proximos30Dias, 20)]
    public async Task Un_aviso_cuya_evidencia_llego_como_solo_conclusion_de_aptitud_no_lleva_fecha_aunque_el_tipo_no_revele_salud(
        ModoAvisosVencimientoInbound modo, int dias)
    {
        // El tipo del catálogo no está marcado: revela salud porque la evidencia llegó como solo conclusión de aptitud.
        var reconocimiento = Tipo("Reconocimiento médico de empresa", AmbitoAplicacion.Trabajador, GrupoTipoDocumento.HabilitacionesYOficios);
        Requisito(_plantilla, reconocimiento, ModoVigenciaRequisito.Fija, 12);
        var t = Guid.NewGuid();
        Dar(t, "Pilar Sanjuán Aznar", _formacion, new DateOnly(2026, 6, 1));
        Dar(t, "Pilar Sanjuán Aznar", reconocimiento, Dia.AddDays(dias).AddMonths(-12), conclusion: ConclusionAptitud.Apto);
        Dar(null, "Montajes Moncayo S.L.", _seguro, new DateOnly(2026, 1, 1), venc: new DateOnly(2027, 1, 1));

        var aviso = (await Pedir(Dia, modo: modo)).EmpresasContratistas.Single().Avisos.Should().ContainSingle().Subject;

        aviso.Requisito.Should().Be("Reconocimiento médico de empresa");
        aviso.Vencimiento.Should().BeNull();
        aviso.Ola.Should().BeNull();
    }

    [Fact]
    public void El_validador_rechaza_un_dia_anterior_a_hoy_y_admite_hoy_un_dia_futuro_o_ninguno()
    {
        using var reloj = DiaDeNegocio.FijarRelojEnEsteFlujo(new RelojFijo(Ahora));
        var validador = new ObtenerReclamacionRequisitosInboundQueryValidator();

        validador.Validate(new ObtenerReclamacionRequisitosInboundQuery(Dia.AddDays(-1))).IsValid.Should().BeFalse();
        validador.Validate(new ObtenerReclamacionRequisitosInboundQuery(Dia)).IsValid.Should().BeTrue();
        validador.Validate(new ObtenerReclamacionRequisitosInboundQuery(Dia.AddDays(1))).IsValid.Should().BeTrue();
        validador.Validate(new ObtenerReclamacionRequisitosInboundQuery()).IsValid.Should().BeTrue();
        validador.Validate(new ObtenerReclamacionRequisitosInboundQuery(Dia, (ModoAvisosVencimientoInbound)99)).IsValid.Should().BeFalse();
    }

    [Fact]
    public async Task Sin_el_pipeline_un_dia_pasado_se_trata_como_hoy()
    {
        Dar(null, "Montajes Moncayo S.L.", _seguro, new DateOnly(2026, 1, 1), venc: Dia.AddDays(7));
        Dar(Guid.NewGuid(), "Pilar Sanjuán Aznar", _formacion, new DateOnly(2026, 6, 1));

        var ayer = await Pedir(Dia.AddDays(-1));

        ayer.EmpresasContratistas.Single().Avisos.Should().ContainSingle()
            .Which.Ola.Should().Be(OlaAvisoVencimientoInbound.Dias7, "con el día de ayer serían 8 días y no tocaría ola");
    }

    [Theory]
    [InlineData(CapacidadInbound.LeerInbound)]
    [InlineData(CapacidadInbound.GestionarInbound)]
    [InlineData(CapacidadInbound.ControlarAcceso)]
    public async Task Sin_ValidarInbound_no_se_obtiene_nada_aunque_haya_datos(CapacidadInbound concedida)
    {
        var resultado = await Consultar(puerta: new AutorizacionInboundSoloCon(concedida));

        resultado.Should().BeEquivalentTo(ReclamacionRequisitosInboundDto.Vacio, "el seguro sin documento daría un pendiente");
    }

    [Fact]
    public async Task Un_usuario_de_portal_no_obtiene_nada_aunque_tenga_la_capacidad()
    {
        var resultado = await Consultar(alcance: new AlcanceDatosServiceFalso(ladoDeGestion: false));

        resultado.Should().BeEquivalentTo(ReclamacionRequisitosInboundDto.Vacio);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task La_Empresa_fuera_del_ambito_de_lectura_conserva_sus_pendientes_o_avisos_sin_razon_social(bool conAviso)
    {
        if (conAviso)
            Dar(null, _montajes.RazonSocial, _seguro, new DateOnly(2026, 1, 1), venc: Dia.AddDays(15));

        var resultado = await Consultar(alcance: new AlcanceDatosServiceFalso(
            tieneAccesoTotal: false, clienteIdsVisibles: [_cliente], centroIdsVisibles: [_centro.Id], empresaIdsVisibles: []));

        var fila = resultado.EmpresasContratistas.Should().ContainSingle().Which;
        fila.EmpresaContratistaId.Should().Be(_montajes.Id);
        fila.EmpresaContratista.Should().BeNull();
        fila.Pendientes.Should().HaveCount(conAviso ? 0 : 1);
        fila.Avisos.Should().HaveCount(conAviso ? 1 : 0);
    }

    [Fact]
    public async Task Una_cartera_acotada_solo_reclama_lo_de_los_Centros_de_su_alcance()
    {
        var centro2 = new Centro(_cliente, Guid.NewGuid(), "Almacén Delta Sur");
        _centros.ListaCentros.Add(centro2);
        var plantilla2 = PlantillaRequisitos.ParaCentro(centro2.Id);
        Requisito(plantilla2, _seguro, ModoVigenciaRequisito.LaPoneElDocumento, null);
        _plantillas.Plantillas.Add(plantilla2);
        var cimentaciones = new Empresa("Cimentaciones Cinca S.A.");
        _empresas.ListaEmpresas.Add(cimentaciones);
        Contrato(centro2.Id, cimentaciones.Id).AnadirParticipacion(Guid.NewGuid(), Dia);

        var resultado = await Consultar(alcance: new AlcanceDatosServiceFalso(
            tieneAccesoTotal: false, clienteIdsVisibles: [_cliente], centroIdsVisibles: [_centro.Id], empresaIdsVisibles: [_montajes.Id]));

        resultado.ParticipacionesSinValorar.Should().Be(0);
        resultado.EmpresasContratistas.Should().ContainSingle("la Empresa del Centro fuera de la cartera no sale ni por nombre")
            .Which.EmpresaContratista.Should().Be("Montajes Moncayo S.L.");
    }

    [Fact]
    public async Task Una_cartera_que_no_ve_al_Cliente_empresarial_del_contrato_no_obtiene_nada()
    {
        _contrato.AnadirParticipacion(Guid.NewGuid(), Dia);

        var resultado = await Consultar(alcance: new AlcanceDatosServiceFalso(
            tieneAccesoTotal: false, clienteIdsVisibles: [Guid.NewGuid()], centroIdsVisibles: [_centro.Id]));

        resultado.Should().BeEquivalentTo(ReclamacionRequisitosInboundDto.Vacio, "el Centro es visible, pero ningún contrato lo es");
    }

    [Fact]
    public async Task Una_cartera_sin_Centros_visibles_no_obtiene_nada()
    {
        var resultado = await Consultar(alcance: new AlcanceDatosServiceFalso(
            tieneAccesoTotal: false, clienteIdsVisibles: [_cliente], centroIdsVisibles: []));

        resultado.Should().BeEquivalentTo(ReclamacionRequisitosInboundDto.Vacio);
    }

    [Fact]
    public async Task Una_subida_del_Tenant_TEC_vinculado_no_oculta_el_seguro_de_otra_Participacion()
    {
        var otra = AnadirParticipacion(Guid.NewGuid());
        Subido(null, _seguro);

        var empresa = (await Consultar()).EmpresasContratistas.Should().ContainSingle().Which;
        empresa.EmpresaContratistaId.Should().Be(otra.Id);
        empresa.Pendientes.Should().ContainSingle().Which.TipoDocumentoId.Should().Be(_seguro.Id);
    }

    [Theory]
    [InlineData(null, true)]
    [InlineData(-1, true)]
    [InlineData(0, true)]
    [InlineData(1, false)]
    public async Task Una_indexacion_tardia_no_acredita_por_si_sola_una_subida_posterior_al_reingreso(int? minutos, bool reclamar)
    {
        var corte = Ahora.UtcDateTime.AddHours(-1);
        AnadirParticipacion(Guid.NewGuid(), Dia.AddDays(-2));
        _contrato.RetirarParticipacion(_montajes.Id, Dia.AddDays(-1), _usuario, corte.AddDays(-1));
        _contrato.AnadirParticipacion(_montajes.Id, Dia, TratamientoRequisitosReingreso.Limpiar, _usuario, corte);
        _subidos.Add(PendienteValidacionInbound.Indexar(new(_contrato.Id, Guid.NewGuid()), null, _seguro.Id,
            Ahora.UtcDateTime, minutos is { } m ? corte.AddMinutes(m) : null));

        (await Consultar()).EmpresasContratistas.Any(e => e.EmpresaContratistaId == _montajes.Id).Should().Be(reclamar);
    }

    [Fact]
    public void La_resolucion_solo_excluye_el_ciclo_y_la_subida_acreditados_y_lee_los_veredictos_una_vez()
    {
        var corte = Ahora.UtcDateTime;
        var subida = corte.AddMinutes(-3);
        var original = Guid.NewGuid();
        var huella = new string('b', 64);
        var emision = Dia.AddDays(-2);
        var decision = VeredictoInbound.Rechazar(new(_contrato.Id, _tenantContratista, original, huella, _seguro.Id,
            emision, null), ViaVeredictoInbound.Manual, CausaRechazoEvidenciaInbound.Incompleto, "Falta una hoja",
            _usuario, corte.AddMinutes(-1));
        var instante = corte.AddSeconds(-5);
        var evidencia = EvidenciaInbound.Registrar(new(_contrato.Id, _tenantContratista, original, Guid.NewGuid()),
            _seguro.Id, new(null, "Montajes", null), emision, null, false, null, new("archivo.pdf", huella),
            _usuario, instante, subida, veredictoPrevio: decision);
        var origen = new PendienteValidacionInbound.Procedencia(_contrato.Id, original);
        var resuelta = PendienteValidacionInbound.Indexar(origen, null, _seguro.Id, instante, subida);
        var posterior = PendienteValidacionInbound.Indexar(origen, null, _seguro.Id, corte, subida);
        var otraSubida = PendienteValidacionInbound.Indexar(origen, null, _seguro.Id, subida, subida.AddSeconds(-1));
        var otroSujeto = PendienteValidacionInbound.Indexar(origen, Guid.NewGuid(), _seguro.Id, subida, subida);
        var futura = PendienteValidacionInbound.Indexar(origen, null, _seguro.Id, corte.AddSeconds(1), subida);
        var sinTipo = PendienteValidacionInbound.Indexar(origen, null, null, subida, subida);
        var sinFecha = PendienteValidacionInbound.Indexar(origen, null, _seguro.Id, subida);
        var otroTipo = PendienteValidacionInbound.Indexar(origen, null, _formacion.Id, subida, subida);
        var otroTenant = PendienteValidacionInbound.Indexar(origen, null, _seguro.Id, subida, subida);
        var otroContrato = PendienteValidacionInbound.Indexar(new(Guid.NewGuid(), original), null, _seguro.Id, subida, subida);
        var otroDocumento = PendienteValidacionInbound.Indexar(new(_contrato.Id, Guid.NewGuid()), null, _seguro.Id, subida, subida);
        _subidos.AddRange([resuelta, posterior, otraSubida, otroSujeto, futura, sinTipo, sinFecha, otroTipo,
            otroTenant, otroContrato, otroDocumento]);
        var propietario = Guid.NewGuid();
        TenantDeEntidad.Fijar(_contrato, propietario);
        TenantDeEntidad.Fijar(evidencia, propietario);
        TenantDeEntidad.Fijar(decision, propietario);
        foreach (var entrada in _subidos)
            TenantDeEntidad.Fijar(entrada, entrada == otroTenant ? Guid.NewGuid() : propietario);
        var lecturas = 0;
        IEnumerable<VeredictoInbound> Decisiones()
        {
            lecturas++;
            yield return decision;
            yield return decision; // Dos coincidencias de la misma entrada tampoco multiplican las demás.
        }

        var filas = PendientesSinVeredicto.AlCorte(new TestAsyncQueryable<PendienteValidacionInbound>(_subidos.AsQueryable()),
            _contratos.ContratosAcceso, new[] { evidencia }.AsQueryable(), Decisiones().AsQueryable(), corte).ToList();

        filas.Should().Equal(posterior, otraSubida, otroSujeto, sinTipo, sinFecha, otroTipo, otroTenant, otroContrato, otroDocumento);
        lecturas.Should().Be(1);
    }

    [Fact]
    public async Task El_rechazo_solo_se_reclama_al_materializar_la_misma_subida_aunque_el_indice_siga_pendiente()
    {
        var ahora = Ahora.UtcDateTime;
        var subida = ahora.AddMinutes(-3);
        var original = Guid.NewGuid();
        var pendiente = PendienteValidacionInbound.Indexar(new(_contrato.Id, original), null, _seguro.Id, subida, subida);
        _subidos.Add(pendiente);
        var emision = Dia.AddDays(-2);
        var huella = new string('b', 64);
        var decision = VeredictoInbound.Rechazar(new(_contrato.Id, _tenantContratista, original, huella, _seguro.Id,
            emision, null), ViaVeredictoInbound.Manual, CausaRechazoEvidenciaInbound.Incompleto, "Falta una hoja",
            _usuario, ahora.AddMinutes(-1));
        _veredictos.Add(decision);
        (await Consultar()).EmpresasContratistas.Should().BeEmpty();

        var evidencia = EvidenciaInbound.Registrar(new(_contrato.Id, _tenantContratista, original, Guid.NewGuid()),
            _seguro.Id, new(null, "Montajes", null), emision, null, false, null, new("archivo.pdf", huella),
            _usuario, ahora.AddSeconds(-5), subida, veredictoPrevio: decision);
        (await Consultar()).EmpresasContratistas.Should().BeEmpty();
        _evidencias.Add(evidencia);
        (await Consultar()).EmpresasContratistas.Single().Pendientes.Should().ContainSingle();
        pendiente.EstaPendiente.Should().BeTrue();

        _subidos.Clear();
        _subidos.Add(PendienteValidacionInbound.Indexar(new(_contrato.Id, original), null, _seguro.Id, ahora.AddSeconds(-55), subida));
        (await Consultar()).EmpresasContratistas.Single().Pendientes.Should().ContainSingle();
        evidencia.Validar(Guid.NewGuid(), ahora.AddSeconds(-3));
        evidencia.Rechazar(CausaRechazoEvidenciaInbound.Ilegible, "Copia ilegible", _usuario, ahora);
        (await Consultar()).EmpresasContratistas.Single().Pendientes.Should().ContainSingle();

        _subidos.Clear();
        _subidos.Add(PendienteValidacionInbound.Indexar(new(_contrato.Id, original), null, _seguro.Id, subida, subida.AddSeconds(-1)));
        (await Consultar()).EmpresasContratistas.Should().BeEmpty();

        _subidos.Clear();
        _subidos.Add(PendienteValidacionInbound.Indexar(new(_contrato.Id, original), null, _seguro.Id, ahora, subida));
        (await Consultar()).EmpresasContratistas.Should().BeEmpty();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Deshacer_o_descartar_una_validacion_no_reclama_de_nuevo_el_seguro(bool deshacer)
    {
        var registro = Ahora.UtcDateTime.AddMinutes(-1);
        var subida = registro.AddSeconds(-1);
        var original = Guid.NewGuid();
        _subidos.Add(PendienteValidacionInbound.Indexar(new(_contrato.Id, original), null, _seguro.Id, subida, subida));
        var decision = VeredictoInbound.Validar(new(_contrato.Id, _tenantContratista, original, new string('b', 64),
            _seguro.Id, Dia.AddDays(-2), null), ViaVeredictoInbound.Manual, _usuario, registro);
        if (deshacer)
            decision.Deshacer(_usuario, registro.AddSeconds(1));
        else
            decision.Descartar(Ahora.UtcDateTime);
        _veredictos.Add(decision);
        (await Consultar()).EmpresasContratistas.Should().BeEmpty();
    }

    [Fact]
    public async Task Una_indexacion_posterior_al_corte_no_oculta_el_seguro_ni_al_consultar_manana()
    {
        _subidos.Add(PendienteValidacionInbound.Indexar(new(_contrato.Id, Guid.NewGuid()), null, _seguro.Id,
            Ahora.UtcDateTime.AddSeconds(1), subidoEnUtc: Ahora.UtcDateTime));
        foreach (var dia in new[] { Dia, Dia.AddDays(1) })
            (await Pedir(dia)).EmpresasContratistas.Single(e => e.EmpresaContratistaId == _montajes.Id)
                .Pendientes.Should().ContainSingle();
    }

    [Fact]
    public async Task Un_requisito_sin_documento_validado_con_un_documento_subido_sin_veredicto_no_se_reclama()
    {
        // IN-D7 (Chris, 2026-11-30): la Empresa contratista ya subió el seguro y espera veredicto.
        Subido(null, _seguro);
        Dar(Guid.NewGuid(), "Pilar Sanjuán Aznar", _formacion, new DateOnly(2026, 6, 1));

        (await Consultar()).Should().BeEquivalentTo(ReclamacionRequisitosInboundDto.Vacio);
    }

    [Fact]
    public async Task Un_documento_rechazado_y_sin_otro_subido_se_reclama_aunque_el_indice_tenga_su_entrada_con_veredicto()
    {
        // IN-D7: un veredicto saca la entrada del índice; lo rechazado vuelve a reclamarse.
        var ivan = Guid.NewGuid();
        Dar(ivan, "Iván Bescós Lacasa", _formacion, new DateOnly(2026, 6, 1))
            .Rechazar(CausaRechazoEvidenciaInbound.Ilegible, "Escaneo ilegible", _usuario, Ahora.UtcDateTime);
        Subido(ivan, _formacion).ResolverConVeredicto(Ahora.UtcDateTime);
        Dar(null, "Montajes Moncayo S.L.", _seguro, new DateOnly(2026, 1, 1), venc: new DateOnly(2027, 1, 1));

        var pendiente = (await Consultar()).EmpresasContratistas.Single().Pendientes.Should().ContainSingle().Subject;

        pendiente.TrabajadorOrigenId.Should().Be(ivan);
    }

    [Fact]
    public async Task Lo_subido_sin_validar_solo_quita_el_requisito_de_su_sujeto()
    {
        var ivan = Guid.NewGuid();
        var pilar = Guid.NewGuid();
        Dar(ivan, "Iván Bescós Lacasa", _formacion, new DateOnly(2026, 6, 1))
            .Rechazar(CausaRechazoEvidenciaInbound.Ilegible, "Escaneo ilegible", _usuario, Ahora.UtcDateTime);
        Dar(pilar, "Pilar Sanjuán Aznar", _formacion, new DateOnly(2026, 6, 1))
            .Rechazar(CausaRechazoEvidenciaInbound.Ilegible, "Escaneo ilegible", _usuario, Ahora.UtcDateTime);
        Subido(pilar, _formacion);

        var empresa = (await Consultar()).EmpresasContratistas.Should().ContainSingle().Subject;

        empresa.Pendientes.Should().Contain(p => p.TrabajadorOrigenId == ivan);
        empresa.Pendientes.Should().NotContain(p => p.TrabajadorOrigenId == pilar);
        empresa.Pendientes.Should().Contain(p => p.Sujeto == SujetoDelRequisitoInbound.EmpresaContratista,
            "lo subido para Pilar no cubre el seguro de la Empresa contratista");
    }

    [Fact]
    public async Task El_No_aplica_y_el_ajuste_solo_afectan_a_su_contrato_aunque_los_Centros_compartan_exigencias()
    {
        var sur = new Centro(_cliente, Guid.NewGuid(), "Almacén Delta Sur");
        _centros.ListaCentros.Add(sur);
        var contratoSur = Contrato(sur.Id, _montajes.Id);
        var comunes = PlantillaRequisitos.ParaExigenciasDe(_cliente);
        var recibo = Tipo("Recibo del seguro", AmbitoAplicacion.Empresa, GrupoTipoDocumento.SegurosYMutua);
        var certificado = Tipo("Certificado de cobertura", AmbitoAplicacion.Empresa, GrupoTipoDocumento.SegurosYMutua);
        var exento = Requisito(comunes, recibo, ModoVigenciaRequisito.LaPoneElDocumento, null);
        var ajustado = Requisito(comunes, certificado, ModoVigenciaRequisito.LaPoneElDocumento, null);
        _plantillas.Plantillas.Add(comunes);
        _plantillasConsulta.Excepciones.Add(ExcepcionRequisito.Marcar(
            _contrato.Id, exento, null, "Pago exento", "Ana Ruiz", "Directora de PRL", Guid.NewGuid(),
            _usuario, Dia, null, Dia));
        _plantillasConsulta.Ajustes.Add(AjusteRequisitoContrato.Modificar(
            _contrato.Id, ajustado, certificado, new ValoresModificadosRequisito(null, null, null, false),
            "Solo informativo", _usuario, Dia, null, Dia));
        Subido(null, _seguro);

        var empresa = (await Consultar()).EmpresasContratistas.Single();

        empresa.Pendientes.Select(p => (p.CentroId, p.ContratoAccesoId, p.TipoDocumentoId)).Should().BeEquivalentTo(
            new[] { (sur.Id, contratoSur.Id, recibo.Id), (sur.Id, contratoSur.Id, certificado.Id) });
        empresa.Avisos.Should().BeEmpty();
    }

    [Fact]
    public async Task Solo_acredita_la_equivalencia_de_su_Centro_con_ambos_tipos_sin_archivar()
    {
        var sur = new Centro(_cliente, Guid.NewGuid(), "Almacén Delta Sur");
        _centros.ListaCentros.Add(sur);
        var contratoSur = Contrato(sur.Id, _montajes.Id);
        var plantillaSur = PlantillaRequisitos.ParaCentro(sur.Id);
        var seguroSur = Requisito(plantillaSur, _seguro, ModoVigenciaRequisito.LaPoneElDocumento, null);
        _plantillas.Plantillas.Add(plantillaSur);
        var poliza = Tipo("Póliza general", AmbitoAplicacion.Empresa, GrupoTipoDocumento.SegurosYMutua);
        var anterior = Tipo("Póliza anterior", AmbitoAplicacion.Empresa, GrupoTipoDocumento.SegurosYMutua);
        _plantillasConsulta.Equivalencias.Add(EquivalenciaDocumental.Crear(poliza, _seguroDelCentro));
        _plantillasConsulta.Equivalencias.Add(EquivalenciaDocumental.Crear(anterior, seguroSur));
        Subido(null, poliza);
        Subido(null, poliza, contratoSur);
        Subido(null, anterior, contratoSur);
        anterior.Archivar(sustituto: null);

        var empresa = (await Consultar()).EmpresasContratistas.Single();

        var pendiente = empresa.Pendientes.Should().ContainSingle().Subject;
        (pendiente.CentroId, pendiente.ContratoAccesoId, pendiente.TipoDocumentoId).Should().Be((sur.Id, contratoSur.Id, _seguro.Id));
        pendiente.Causa.Should().Be(CausaNoAptitudInbound.SinDocumentoValidado);
        empresa.Avisos.Should().BeEmpty();
    }

    [Fact]
    public async Task El_lote_reclama_solo_lo_que_falta_en_cada_Centro_aunque_se_repitan_la_Empresa_y_el_Trabajador()
    {
        var sur = new Centro(_cliente, Guid.NewGuid(), "Almacén Delta Sur");
        _centros.ListaCentros.Add(sur);
        var plantilla = PlantillaRequisitos.ParaCentro(sur.Id);
        Requisito(plantilla, _seguro, ModoVigenciaRequisito.LaPoneElDocumento, null);
        Requisito(plantilla, _formacion, ModoVigenciaRequisito.Fija, 12);
        _plantillas.Plantillas.Add(plantilla);
        var contratoSur = Contrato(sur.Id, _montajes.Id);
        var pilar = Guid.NewGuid();
        foreach (var contrato in new[] { _contrato, contratoSur })
            Dar(pilar, "Pilar", _formacion, new DateOnly(2026, 6, 1), contrato)
                .Rechazar(CausaRechazoEvidenciaInbound.Ilegible, "Escaneo ilegible", _usuario, Ahora.UtcDateTime);
        Subido(pilar, _formacion, contratoSur);
        Subido(null, _seguro, _contrato);

        var empresa = (await Consultar()).EmpresasContratistas.Single();

        _contratos.TenantsTecConsultados.Should().Equal(_tenantContratista);
        empresa.Pendientes.Select(p => (p.CentroId, p.ContratoAccesoId, p.TipoDocumentoId, p.TrabajadorOrigenId)).Should().Equal(
            (_centro.Id, _contrato.Id, _formacion.Id, (Guid?)pilar),
            (sur.Id, contratoSur.Id, _seguro.Id, (Guid?)null));
        empresa.Avisos.Should().BeEmpty();
    }

    [Fact]
    public async Task Lo_subido_en_un_contrato_no_quita_el_requisito_de_otro_contrato_de_la_misma_Empresa_en_el_mismo_Centro()
    {
        // Dos contratos de acceso de la misma Empresa contratista en el mismo Centro: el seguro solo se subió en el primero.
        var contratoB = Contrato(_centro.Id, _montajes.Id);
        Subido(null, _seguro);
        Dar(Guid.NewGuid(), "Pilar Sanjuán Aznar", _formacion, new DateOnly(2026, 6, 1));

        var pendiente = (await Consultar()).EmpresasContratistas.Should().ContainSingle().Subject
            .Pendientes.Should().ContainSingle("el seguro del primer contrato ya está subido").Subject;

        pendiente.ContratoAccesoId.Should().Be(contratoB.Id, "lo subido en el contrato A no acredita el contrato B");
        pendiente.TipoDocumentoId.Should().Be(_seguro.Id);
        pendiente.Sujeto.Should().Be(SujetoDelRequisitoInbound.EmpresaContratista);
    }

    [Fact]
    public async Task Lo_subido_de_un_tipo_con_equivalencia_activa_no_se_reclama()
    {
        var poliza = Tipo("Póliza de responsabilidad civil general", AmbitoAplicacion.Empresa, GrupoTipoDocumento.SegurosYMutua);
        _plantillasConsulta.Equivalencias.Add(EquivalenciaDocumental.Crear(poliza, _seguroDelCentro));
        Subido(null, poliza);
        Dar(Guid.NewGuid(), "Pilar Sanjuán Aznar", _formacion, new DateOnly(2026, 6, 1));

        (await Consultar()).Should().BeEquivalentTo(ReclamacionRequisitosInboundDto.Vacio,
            "la póliza equivalente subida acreditaría el único nivel del seguro");
    }

    [Fact]
    public async Task Una_poliza_subida_de_tipo_archivado_no_evita_reclamar_el_seguro()
    {
        var poliza = Tipo("Póliza de responsabilidad civil general", AmbitoAplicacion.Empresa, GrupoTipoDocumento.SegurosYMutua);
        _plantillasConsulta.Equivalencias.Add(EquivalenciaDocumental.Crear(poliza, _seguroDelCentro));
        Subido(null, poliza);
        Dar(Guid.NewGuid(), "Pilar Sanjuán Aznar", _formacion, new DateOnly(2026, 6, 1));
        poliza.Archivar(sustituto: null);

        var pendiente = (await Consultar()).EmpresasContratistas.Single().Pendientes.Should().ContainSingle().Subject;

        pendiente.TipoDocumentoId.Should().Be(_seguro.Id);
        pendiente.Causa.Should().Be(CausaNoAptitudInbound.SinDocumentoValidado);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Si_solo_bloquea_se_protege_tanto_el_tipo_ausente_como_la_conclusion_transcrita(bool faltaTipo)
    {
        var otro = Tipo("Otro carné", AmbitoAplicacion.Trabajador, GrupoTipoDocumento.HabilitacionesYOficios);
        var requisito = _plantilla.Requisitos.Single(r => r.TipoDocumentoId == _formacion.Id);
        _plantillasConsulta.Equivalencias.Add(EquivalenciaDocumental.Crear(otro, requisito));
        _formacion.Archivar(sustituto: null);
        var pilar = Guid.NewGuid();
        Dar(null, "Montajes Moncayo S.L.", _seguro, Dia, venc: Dia.AddDays(100));
        Dar(pilar, "Pilar Sanjuán Aznar", _formacion, new DateOnly(2025, 6, 1));
        if (faltaTipo)
            _tipos.ListaTiposDocumento.Remove(otro);
        else
            Dar(pilar, "Pilar Sanjuán Aznar", otro, Dia, conclusion: ConclusionAptitud.Apto);

        var pendiente = (await Consultar()).EmpresasContratistas.Single().Pendientes.Single();

        pendiente.TipoDocumentoId.Should().Be(_formacion.Id);
        pendiente.Causa.Should().BeNull();
        pendiente.Vencimiento.Should().BeNull();
    }

    private TipoDocumento EquivalenteMedico()
    {
        var aptitud = Tipo("Certificado de aptitud médica", AmbitoAplicacion.Trabajador, GrupoTipoDocumento.VigilanciaDeLaSalud,
            SensibilidadDocumental.CategoriaEspecialSalud);
        aptitud.EstablecerSoloConclusionAptitud(true);
        var requisito = _plantilla.Requisitos.Single(r => r.TipoDocumentoId == _formacion.Id);
        _plantillasConsulta.Equivalencias.Add(EquivalenciaDocumental.Crear(aptitud, requisito));
        return aptitud;
    }

    [Theory]
    [InlineData(ConclusionAptitud.Apto)]
    [InlineData(ConclusionAptitud.NoApto)]
    public async Task Se_reclama_el_carne_en_tolerancia_con_su_vencimiento_aunque_haya_un_equivalente_archivado(
        ConclusionAptitud conclusion)
    {
        var aptitud = EquivalenteMedico();
        var pilar = Guid.NewGuid();
        Dar(null, "Montajes Moncayo S.L.", _seguro, Dia, venc: Dia.AddDays(100));
        Dar(pilar, "Pilar Sanjuán Aznar", _formacion, new DateOnly(2025, 11, 10));
        Dar(pilar, "Pilar Sanjuán Aznar", aptitud, new DateOnly(conclusion == ConclusionAptitud.Apto ? 2026 : 2025, 6, 1),
            conclusion: conclusion);
        aptitud.Archivar(sustituto: null);

        var empresa = (await Consultar()).EmpresasContratistas.Single();

        empresa.Avisos.Should().BeEmpty();
        empresa.Pendientes.Should().Equal(new RequisitoPendienteDto(
            _contrato.Id, _centro.Id, _formacion.Id, _formacion.Nombre, SujetoDelRequisitoInbound.Trabajador,
            pilar, "Pilar Sanjuán Aznar", true, null, Dia.AddDays(-7)));
    }

    [Fact]
    public async Task El_aviso_del_carne_vigente_conserva_fecha_y_ola_con_un_equivalente_medico_archivado()
    {
        var aptitud = EquivalenteMedico();
        var pilar = Guid.NewGuid();
        Dar(null, "Montajes Moncayo S.L.", _seguro, Dia, venc: Dia.AddDays(100));
        Dar(pilar, "Pilar Sanjuán Aznar", _formacion, Dia.AddDays(-30), venc: Dia.AddDays(15));
        Dar(pilar, "Pilar Sanjuán Aznar", aptitud, Dia, conclusion: ConclusionAptitud.Apto);
        aptitud.Archivar(sustituto: null);

        var empresa = (await Consultar()).EmpresasContratistas.Single();

        empresa.Pendientes.Should().BeEmpty();
        empresa.Avisos.Should().Equal(new AvisoVencimientoDto(
            _contrato.Id, _centro.Id, _formacion.Id, _formacion.Nombre, SujetoDelRequisitoInbound.Trabajador,
            pilar, "Pilar Sanjuán Aznar", OlaAvisoVencimientoInbound.Dias15, Dia.AddDays(15)));
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public async Task Sin_carne_la_reclamacion_entera_es_identica_con_y_sin_No_apto_del_equivalente_archivado(
        bool ajeno, bool vigente)
    {
        var aptitud = EquivalenteMedico();
        aptitud.Archivar(sustituto: null);
        var otro = Contrato(_centro.Id, Guid.NewGuid());
        otro.Suspender();
        var pilar = Guid.NewGuid();
        var otroCarne = Tipo("Otro carné", AmbitoAplicacion.Trabajador, GrupoTipoDocumento.HabilitacionesYOficios);
        Dar(null, "Montajes Moncayo S.L.", _seguro, Dia, venc: Dia.AddDays(100));
        Dar(pilar, "Pilar Sanjuán Aznar", otroCarne, Dia);
        Dar(Guid.NewGuid(), "Ana Ruiz", otroCarne, Dia);
        var control = await Consultar();
        var empresa = control.EmpresasContratistas.Single();
        empresa.Avisos.Should().BeEmpty();
        empresa.Pendientes.Should().HaveCount(2).And.OnlyContain(p => p.TipoDocumentoId == _formacion.Id
            && !p.EnTolerancia && p.Causa == null && p.Vencimiento == null);

        Dar(pilar, "Pilar Sanjuán Aznar", aptitud, new DateOnly(vigente ? 2026 : 2025, 6, 1),
            ajeno ? otro : _contrato, conclusion: ConclusionAptitud.NoApto);

        (await Consultar()).Should().BeEquivalentTo(control, opciones => opciones.WithStrictOrdering());
    }

    [Theory]
    [InlineData(ConclusionAptitud.NoApto)]
    [InlineData(ConclusionAptitud.Apto)]
    public async Task Se_reclama_el_tipo_propio_sin_revelar_la_conclusion_del_equivalente_archivado(ConclusionAptitud conclusion)
    {
        var aptitud = EquivalenteMedico();
        var pilar = Guid.NewGuid();
        Dar(null, "Montajes Moncayo S.L.", _seguro, new DateOnly(2026, 1, 1), venc: new DateOnly(2027, 1, 1));
        // El «No apto» bloquea aunque haya formación vigente. El «Apto» por sí solo no la acredita.
        if (conclusion == ConclusionAptitud.NoApto)
            Dar(pilar, "Pilar Sanjuán Aznar", _formacion, new DateOnly(2026, 9, 1));
        Dar(pilar, "Pilar Sanjuán Aznar", aptitud, new DateOnly(2026, 6, 1), conclusion: conclusion);
        Subido(pilar, aptitud);
        aptitud.Archivar(sustituto: null);

        var pendiente = (await Consultar()).EmpresasContratistas.Single().Pendientes.Should().ContainSingle().Subject;

        pendiente.TipoDocumentoId.Should().Be(_formacion.Id);
        pendiente.Causa.Should().BeNull();
        pendiente.Vencimiento.Should().BeNull();
    }

    [Fact]
    public async Task Lo_subido_de_un_tipo_con_equivalencia_retirada_se_sigue_reclamando()
    {
        var poliza = Tipo("Póliza de responsabilidad civil general", AmbitoAplicacion.Empresa, GrupoTipoDocumento.SegurosYMutua);
        var equivalencia = EquivalenciaDocumental.Crear(poliza, _seguroDelCentro);
        equivalencia.Retirar();
        _plantillasConsulta.Equivalencias.Add(equivalencia);
        Subido(null, poliza);
        Dar(Guid.NewGuid(), "Pilar Sanjuán Aznar", _formacion, new DateOnly(2026, 6, 1));

        var pendiente = (await Consultar()).EmpresasContratistas.Single().Pendientes.Should().ContainSingle().Subject;

        pendiente.TipoDocumentoId.Should().Be(_seguro.Id, "una equivalencia retirada no acredita");
    }

    [Fact]
    public async Task Lo_subido_que_solo_acredita_uno_de_los_niveles_no_quita_el_requisito()
    {
        // El Centro admite la póliza como equivalente del seguro; las exigencias del Cliente empresarial piden el seguro sin
        // equivalencia. El valorador valora cada nivel con sus tipos y se queda con el peor: la póliza no acreditaría el segundo.
        var poliza = Tipo("Póliza de responsabilidad civil general", AmbitoAplicacion.Empresa, GrupoTipoDocumento.SegurosYMutua);
        _plantillasConsulta.Equivalencias.Add(EquivalenciaDocumental.Crear(poliza, _seguroDelCentro));
        var exigencias = PlantillaRequisitos.ParaExigenciasDe(_cliente);
        Requisito(exigencias, _seguro, ModoVigenciaRequisito.LaPoneElDocumento, null);
        _plantillas.Plantillas.Add(exigencias);
        Subido(null, poliza);
        Dar(Guid.NewGuid(), "Pilar Sanjuán Aznar", _formacion, new DateOnly(2026, 6, 1));

        var pendiente = (await Consultar()).EmpresasContratistas.Single().Pendientes.Should().ContainSingle().Subject;
        pendiente.TipoDocumentoId.Should().Be(_seguro.Id);

        // Con el seguro propio subido, los dos niveles quedan cubiertos y ya no se reclama.
        Subido(null, _seguro);
        (await Consultar()).Should().BeEquivalentTo(ReclamacionRequisitosInboundDto.Vacio);
    }

    [Fact]
    public async Task Dos_equivalentes_pendientes_distintos_pueden_cubrir_los_dos_niveles_del_requisito()
    {
        var poliza = Tipo("Póliza de responsabilidad civil general", AmbitoAplicacion.Empresa, GrupoTipoDocumento.SegurosYMutua);
        var certificado = Tipo("Certificado de cobertura", AmbitoAplicacion.Empresa, GrupoTipoDocumento.SegurosYMutua);
        var exigencias = PlantillaRequisitos.ParaExigenciasDe(_cliente);
        var seguroDelClienteEmpresarial = Requisito(exigencias, _seguro, ModoVigenciaRequisito.LaPoneElDocumento, null);
        _plantillas.Plantillas.Add(exigencias);
        _plantillasConsulta.Equivalencias.Add(EquivalenciaDocumental.Crear(poliza, _seguroDelCentro));
        _plantillasConsulta.Equivalencias.Add(EquivalenciaDocumental.Crear(certificado, seguroDelClienteEmpresarial));
        Dar(Guid.NewGuid(), "Pilar Sanjuán Aznar", _formacion, new DateOnly(2026, 6, 1));
        Subido(null, poliza);

        var pendiente = (await Consultar()).EmpresasContratistas.Single().Pendientes.Should().ContainSingle().Which;
        pendiente.TipoDocumentoId.Should().Be(_seguro.Id);

        Subido(null, certificado);

        (await Consultar()).Should().BeEquivalentTo(ReclamacionRequisitosInboundDto.Vacio);
    }

    [Fact]
    public async Task Una_entrada_retirada_del_indice_no_quita_el_requisito()
    {
        Subido(null, _seguro).Retirar(Ahora.UtcDateTime);
        Dar(Guid.NewGuid(), "Pilar Sanjuán Aznar", _formacion, new DateOnly(2026, 6, 1));

        var pendiente = (await Consultar()).EmpresasContratistas.Single().Pendientes.Should().ContainSingle().Subject;

        pendiente.TipoDocumentoId.Should().Be(_seguro.Id, "lo retirado ya no espera veredicto");
    }

    [Theory]
    [InlineData(10, true)]
    [InlineData(40, true)]
    [InlineData(41, false)]
    public async Task Con_el_rango_de_30_dias_y_un_dia_futuro_el_rango_cuenta_desde_el_dia_pedido(int vencimientoEnDias, bool sale)
    {
        var diaPedido = Dia.AddDays(10);
        Dar(null, "Montajes Moncayo S.L.", _seguro, new DateOnly(2026, 1, 1), venc: Dia.AddDays(vencimientoEnDias));
        Dar(Guid.NewGuid(), "Pilar Sanjuán Aznar", _formacion, new DateOnly(2026, 6, 1));

        var resultado = await Pedir(diaPedido, modo: ModoAvisosVencimientoInbound.Proximos30Dias);

        if (sale)
        {
            var aviso = resultado.EmpresasContratistas.Single().Avisos.Should().ContainSingle().Subject;
            aviso.Vencimiento.Should().Be(Dia.AddDays(vencimientoEnDias));
            aviso.Ola.Should().BeNull();
        }
        else
        {
            resultado.Should().BeEquivalentTo(ReclamacionRequisitosInboundDto.Vacio, "vence 31 días después del día pedido");
        }
    }

    [Fact]
    public async Task Cada_fila_lleva_el_tipo_del_requisito_que_la_produce()
    {
        // Dos requisitos de la Empresa contratista con resultados distintos: el tipo, el nombre y el resultado van emparejados.
        var corriente = Tipo("Certificado de estar al corriente con la Seguridad Social", AmbitoAplicacion.Empresa,
            GrupoTipoDocumento.SegurosYMutua);
        Requisito(_plantilla, corriente, ModoVigenciaRequisito.LaPoneElDocumento, null);
        Dar(null, "Montajes Moncayo S.L.", corriente, new DateOnly(2026, 1, 1), venc: Dia.AddDays(7));
        Dar(Guid.NewGuid(), "Pilar Sanjuán Aznar", _formacion, new DateOnly(2026, 6, 1));

        var empresa = (await Consultar()).EmpresasContratistas.Should().ContainSingle().Subject;

        var pendiente = empresa.Pendientes.Should().ContainSingle().Subject;
        pendiente.TipoDocumentoId.Should().Be(_seguro.Id);
        pendiente.Requisito.Should().Be("Seguro de responsabilidad civil");
        var aviso = empresa.Avisos.Should().ContainSingle().Subject;
        aviso.TipoDocumentoId.Should().Be(corriente.Id);
        aviso.Requisito.Should().Be("Certificado de estar al corriente con la Seguridad Social");
    }

    [Fact]
    public async Task Una_entrada_sin_tipo_del_catalogo_no_se_puede_cruzar_y_el_requisito_se_sigue_reclamando()
    {
        Subido(null, null);
        Dar(Guid.NewGuid(), "Pilar Sanjuán Aznar", _formacion, new DateOnly(2026, 6, 1));

        var pendiente = (await Consultar()).EmpresasContratistas.Single().Pendientes.Should().ContainSingle().Subject;

        pendiente.Sujeto.Should().Be(SujetoDelRequisitoInbound.EmpresaContratista);
    }

    [Theory]
    [InlineData(ModoAvisosVencimientoInbound.OlasDelDia)]
    [InlineData(ModoAvisosVencimientoInbound.Proximos30Dias)]
    public async Task Un_requisito_a_punto_de_vencer_cuya_renovacion_ya_esta_subida_no_sale_en_avisos(ModoAvisosVencimientoInbound modo)
    {
        Dar(null, "Montajes Moncayo S.L.", _seguro, new DateOnly(2026, 1, 1), venc: Dia.AddDays(30));
        Dar(Guid.NewGuid(), "Pilar Sanjuán Aznar", _formacion, new DateOnly(2026, 6, 1));
        Subido(null, _seguro);

        (await Pedir(Dia, modo: modo)).Should().BeEquivalentTo(ReclamacionRequisitosInboundDto.Vacio);
    }

    [Fact]
    public async Task Un_contrato_que_no_cuenta_hoy_no_reclama_nada()
    {
        _contrato.Suspender();

        (await Consultar()).Should().BeEquivalentTo(ReclamacionRequisitosInboundDto.Vacio);
    }

    [Fact]
    public async Task La_previa_cuenta_solo_originales_aceptados_del_nivel_incluso_por_equivalencia()
    {
        var poliza = Tipo("Póliza de responsabilidad civil general", AmbitoAplicacion.Empresa, GrupoTipoDocumento.SegurosYMutua);
        _plantillasConsulta.Equivalencias.Add(EquivalenciaDocumental.Crear(poliza, _seguroDelCentro));
        Dar(null, "Montajes", poliza, Dia);
        Dar(null, "Montajes", _seguro, Dia);
        Dar(null, "Montajes", _seguro, Dia)
            .Rechazar(CausaRechazoEvidenciaInbound.Ilegible, "Copia ilegible", _usuario, Ahora.UtcDateTime);
        Dar(null, "Otra", _seguro, Dia, tenantTecId: Guid.NewGuid());
        Dar(Guid.NewGuid(), "Pilar", _formacion, Dia);

        (await Impacto()).Should().Be(new ImpactoRequisitoInboundDto(Ahora.UtcDateTime, 1, 2));
        _plantillasConsulta.Excepciones.Add(ExcepcionRequisito.Marcar(
            _contrato.Id, _seguroDelCentro, null, "Exento", "Ana Ruiz", "Directora de PRL", Guid.NewGuid(),
            _usuario, Dia, null, Dia));
        (await Impacto()).Should().Be(new ImpactoRequisitoInboundDto(Ahora.UtcDateTime, 0, 0));
    }

    [Fact]
    public async Task La_previa_respeta_el_corte_de_reingreso_y_exige_version_y_permisos_de_edicion_y_validacion()
    {
        Dar(null, "Montajes", _seguro, Dia);
        (await Impacto(version: Guid.NewGuid())).Should().BeNull();
        (await Impacto(puerta: new AutorizacionInboundSoloCon(CapacidadInbound.ValidarInbound))).Should().BeNull();
        (await Impacto(alcance: new AlcanceDatosServiceFalso(ladoDeGestion: false))).Should().BeNull();
        (await Impacto(alcance: new AlcanceDatosServiceFalso(tieneAccesoTotal: false, centroIdsVisibles: []))).Should().BeNull();
        (await Impacto()).Should().Be(new ImpactoRequisitoInboundDto(Ahora.UtcDateTime, 1, 1));
        AnadirParticipacion(Guid.NewGuid(), Dia.AddDays(-2));
        var corte = Ahora.UtcDateTime.AddHours(-1);
        _contrato.RetirarParticipacion(_montajes.Id, Dia.AddDays(-1), _usuario, corte.AddDays(-1));
        _contrato.AnadirParticipacion(_montajes.Id, Dia, TratamientoRequisitosReingreso.Limpiar, _usuario, corte);
        (await Impacto()).Should().Be(new ImpactoRequisitoInboundDto(Ahora.UtcDateTime, 0, 0));
    }

    [Fact]
    public async Task La_previa_reserva_el_nivel_con_equivalencia_de_salud_y_recomprueba_la_cartera()
    {
        var requisito = _plantilla.Requisitos.Single(r => r.TipoDocumentoId == _formacion.Id);
        Dar(Guid.NewGuid(), "Pilar", _formacion, Dia);
        (await Impacto(requisito: requisito.Id)).Should().Be(new ImpactoRequisitoInboundDto(Ahora.UtcDateTime, 1, 1));
        EquivalenteMedico();
        (await Impacto(requisito: requisito.Id)).Should().Be(new ImpactoRequisitoInboundDto(Ahora.UtcDateTime, 0, 0));
        var visibles = new List<Guid> { _centro.Id };
        var alcance = new AlcanceDatosServiceFalso(tieneAccesoTotal: false, centroIdsVisibles: visibles,
            centroIdsParaGestion: visibles);
        (await Impacto(alcance: alcance)).Should().NotBeNull();
        (await Impacto(alcance: alcance, invalidador: new RetirarCartera(visibles))).Should().BeNull();
    }

    /// <summary>Además de la de siempre, a la que le falta el seguro, otra con el seguro al día y un Trabajador sin documentos.</summary>
    private (Empresa Otra, ContratoAcceso Contrato) OtraEmpresaConSoloRecuentos()
    {
        var otra = new Empresa("Limpiezas Gállego S.L.");
        _empresas.ListaEmpresas.Add(otra);
        var contrato = Contrato(_centro.Id, otra.Id);
        Dar(null, otra.RazonSocial, _seguro, Dia, contrato, venc: Dia.AddYears(1));
        _contratos.SembrarAsignacion(contrato, _tenantContratista, Guid.NewGuid());
        return (otra, contrato);
    }

    [Fact]
    public async Task Una_razon_social_que_deja_de_verse_durante_la_lectura_no_vacia_la_lista()
    {
        var (otra, _) = OtraEmpresaConSoloRecuentos();
        var visibles = new List<Guid> { _montajes.Id, otra.Id };
        var alcance = new AlcanceDatosServiceFalso(tieneAccesoTotal: false, clienteIdsVisibles: [_cliente],
            centroIdsVisibles: [_centro.Id], empresaIdsVisibles: visibles);
        var handler = CrearHandler(new MediatorFalso { Respuesta = true }, alcance: alcance,
            invalidador: new AlInvalidar(() => visibles.Remove(otra.Id)));

        var resultado = await handler.Handle(new(Dia, ModoAvisosVencimientoInbound.Proximos30Dias), default);

        var fila = resultado!.EmpresasContratistas.Should().ContainSingle().Which;
        fila.EmpresaContratista.Should().Be(_montajes.RazonSocial);
        fila.Pendientes.Should().NotBeEmpty();
        var recuento = resultado.Comprobaciones.Should().ContainSingle().Which;
        recuento.EmpresaContratistaId.Should().Be(otra.Id);
        recuento.EmpresaContratista.Should().BeNull("esa razón social ya no se puede presentar");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Un_contrato_que_se_suspende_durante_la_lectura_no_se_reclama_y_el_resto_se_conserva(bool elDeLosRecuentos)
    {
        var (_, contratoDeOtra) = OtraEmpresaConSoloRecuentos();
        var suspendido = elDeLosRecuentos ? contratoDeOtra : _contrato;
        var handler = CrearHandler(new MediatorFalso { Respuesta = true }, invalidador: new AlInvalidar(() => suspendido.Suspender()));

        var resultado = await handler.Handle(new(Dia, ModoAvisosVencimientoInbound.Proximos30Dias), default);

        resultado!.EmpresasContratistas.Should().HaveCount(elDeLosRecuentos ? 1 : 0);
        resultado.Comprobaciones.Select(c => c.ContratoAccesoId).Should().Equal(elDeLosRecuentos ? [] : [contratoDeOtra.Id]);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Un_Centro_dado_de_baja_no_se_reclama_y_lo_de_los_demas_se_conserva(bool duranteLaLectura)
    {
        var sur = new Centro(_cliente, Guid.NewGuid(), "Almacén Delta Sur");
        _centros.ListaCentros.Add(sur);
        var plantilla = PlantillaRequisitos.ParaCentro(sur.Id);
        Requisito(plantilla, _seguro, ModoVigenciaRequisito.LaPoneElDocumento, null);
        _plantillas.Plantillas.Add(plantilla);
        var contratoSur = Contrato(sur.Id, _montajes.Id);
        var (_, soloRecuentos) = OtraEmpresaConSoloRecuentos();
        var peticion = new ObtenerReclamacionRequisitosInboundQuery(Dia, ModoAvisosVencimientoInbound.Proximos30Dias);
        var antes = await CrearHandler(new MediatorFalso { Respuesta = true }).Handle(peticion, default);
        antes!.EmpresasContratistas.Single().Pendientes.Select(p => p.CentroId).Should().Contain([_centro.Id, sur.Id], "control antes de la baja");
        antes.Comprobaciones.Should().ContainSingle(c => c.ContratoAccesoId == soloRecuentos.Id);

        void DarDeBaja() => _contratos.CentrosDeBaja.Add(_centro.Id);
        if (!duranteLaLectura)
            DarDeBaja();
        var resultado = await CrearHandler(new MediatorFalso { Respuesta = true },
            invalidador: duranteLaLectura ? new AlInvalidar(DarDeBaja) : null).Handle(peticion, default);

        _contrato.Estado.Should().Be(EstadoContratoAcceso.Activo);
        resultado!.EmpresasContratistas.Should().ContainSingle().Which.Pendientes
            .Should().OnlyContain(p => p.ContratoAccesoId == contratoSur.Id).And.NotBeEmpty();
        resultado.Comprobaciones.Should().BeEmpty();
    }

    [Fact]
    public async Task Las_participaciones_de_un_Centro_dado_de_baja_no_quedan_sin_valorar()
    {
        _contrato.AnadirParticipacion(Guid.NewGuid(), Dia);
        Contrato(Guid.NewGuid(), _montajes.Id).AnadirParticipacion(Guid.NewGuid(), Dia);
        (await Consultar()).ParticipacionesSinValorar.Should().Be(2, "control antes de la baja");

        _contratos.CentrosDeBaja.Add(_centro.Id);

        (await Consultar()).ParticipacionesSinValorar.Should().Be(1);
    }

    [Fact]
    public async Task La_previa_de_un_requisito_no_cuenta_los_originales_de_un_Centro_dado_de_baja()
    {
        Dar(null, "Montajes", _seguro, Dia);
        (await Impacto()).Should().Be(new ImpactoRequisitoInboundDto(Ahora.UtcDateTime, 1, 1), "control antes de la baja");

        _contratos.CentrosDeBaja.Add(_centro.Id);

        (await Impacto()).Should().Be(new ImpactoRequisitoInboundDto(Ahora.UtcDateTime, 0, 0));
    }

    [Fact]
    public async Task Un_contrato_que_termina_durante_la_lectura_tampoco_deja_avisos_de_vencimiento()
    {
        Dar(null, _montajes.RazonSocial, _seguro, Dia, venc: Dia.AddDays(10));
        const ModoAvisosVencimientoInbound modo = ModoAvisosVencimientoInbound.Proximos30Dias;
        (await Pedir(Dia, modo: modo)).EmpresasContratistas.Should().ContainSingle().Which.Avisos.Should().ContainSingle();
        var handler = CrearHandler(new MediatorFalso { Respuesta = true }, invalidador: new AlInvalidar(() =>
            _contrato.Actualizar(Dia.AddDays(-1), CambioNotasContrato.Conservar, _usuario, Ahora.UtcDateTime)));

        var resultado = await handler.Handle(new(Dia, modo), default);

        _contrato.Estado.Should().Be(EstadoContratoAcceso.Activo, "lo que cambia es la vigencia");
        resultado!.EmpresasContratistas.Should().BeEmpty();
    }

    private sealed class AlInvalidar(Action cambio) : IInvalidadorAlcance
    {
        public void Invalidar() => cambio();
    }

    private sealed class RetirarCartera(List<Guid> visibles) : IInvalidadorAlcance
    {
        public void Invalidar() => visibles.Clear();
    }

    [Theory]
    [InlineData(AmbitoAplicacion.Trabajador)]
    [InlineData(AmbitoAplicacion.Empresa)]
    public async Task La_previa_de_alta_cuenta_solo_quien_perderia_el_acceso_y_no_toca_la_plantilla(AmbitoAplicacion ambito)
    {
        var version = _plantilla.Version;
        var trabajador = Guid.NewGuid();
        Dar(null, _montajes.RazonSocial, _seguro, Dia, venc: Dia.AddMonths(6));
        Dar(trabajador, "Ana", _formacion, Dia);
        Dar(Guid.NewGuid(), "Ya sin acceso", _formacion, Dia.AddYears(-2));
        var alta = new AtributosRequisito(OrigenRequisito.PropioTenant, ModoVigenciaRequisito.LaPoneElDocumento,
            null, null, true, null, DestinatarioRequisito.Todos, TiposContratacion.Todos, [], AmbitoDocumentoRequisito.EspecificoCentro);

        var impacto = await Impacto(alta: alta, ambito: ambito);
        impacto!.PerdidasDeAcceso.Should().Be(1);
        impacto.SelloDelImpacto.Should().NotBeNullOrEmpty();
        (await Impacto(alta: alta, ambito: ambito))!.SelloDelImpacto.Should().Be(impacto.SelloDelImpacto);
        impacto.TotalOriginalesEnContratos.Should().Be(0);
        _plantilla.Version.Should().Be(version);
        _plantilla.Requisitos.Should().HaveCount(2);
        (await Impacto(version: Guid.NewGuid(), alta: alta, ambito: ambito)).Should().BeNull();
        (await Impacto(alcance: new AlcanceDatosServiceFalso(ladoDeGestion: false), alta: alta, ambito: ambito)).Should().BeNull();
        (await Impacto(puerta: new AutorizacionInboundSoloCon(CapacidadInbound.ValidarInbound), alta: alta, ambito: ambito)).Should().BeNull();
        _contratos.SembrarAsignacion(_contrato, _tenantContratista, trabajador).Retirar(_usuario, Ahora.UtcDateTime);
        (await Impacto(alta: alta, ambito: ambito))!.PerdidasDeAcceso.Should().Be(0);
        Dar(Guid.NewGuid(), "Otra persona", _formacion, Dia);
        var nuevo = await Impacto(alta: alta, ambito: ambito);
        nuevo!.PerdidasDeAcceso.Should().Be(1);
        nuevo.SelloDelImpacto.Should().NotBe(impacto.SelloDelImpacto);
    }

    [Fact]
    public async Task Si_pierde_la_gestion_durante_el_segundo_calculo_no_se_emite_el_sello_aunque_nadie_pierda_acceso()
    {
        var alta = new AtributosRequisito(OrigenRequisito.PropioTenant, ModoVigenciaRequisito.LaPoneElDocumento,
            null, null, true, null, DestinatarioRequisito.Todos, TiposContratacion.Todos, [], AmbitoDocumentoRequisito.EspecificoCentro);
        (await Impacto(alta: alta, ambito: AmbitoAplicacion.Trabajador))!.PerdidasDeAcceso.Should().Be(0);

        var puerta = new GestionRetiradaDuranteLaSegundaSimulacion();
        (await Impacto(puerta: puerta, alta: alta, ambito: AmbitoAplicacion.Trabajador)).Should().BeNull();
        puerta.Retirada.Should().BeTrue();
    }

    private sealed class GestionRetiradaDuranteLaSegundaSimulacion : IAutorizacionInbound
    {
        private int _consultasDeGestion;
        public bool Retirada { get; private set; }

        public Task<bool> TieneAsync(CapacidadInbound capacidad, CancellationToken cancellationToken)
        {
            if (capacidad == CapacidadInbound.GestionarInbound)
            {
                _consultasDeGestion++;
                return Task.FromResult(!Retirada);
            }
            if (_consultasDeGestion == 2 && capacidad == CapacidadInbound.ValidarInbound)
                Retirada = true;
            return Task.FromResult(true);
        }
    }

    private Task<ImpactoRequisitoInboundDto?> Impacto(
        Guid? version = null, IAutorizacionInbound? puerta = null, AlcanceDatosServiceFalso? alcance = null,
        Guid? requisito = null, IInvalidadorAlcance? invalidador = null,
        AtributosRequisito? alta = null, AmbitoAplicacion? ambito = null) =>
        new ObtenerImpactoRequisitoInboundQueryHandler(
            _contratos, new EvidenciasQueryContextFalso(_evidencias), _plantillasConsulta, _tipos,
            alcance ?? new AlcanceDatosServiceFalso(), puerta ?? new AutorizacionInboundQuePermite(),
            new MediatorFalso { Respuesta = true }, new RelojFijo(Ahora),
            invalidador ?? new InvalidadorAlcanceInerte(), new CurrentUserServiceFalso(_usuario),
            new ActorAuditoriaFijoFalso(ActorAuditoria.Normal(_usuario)), new Configuracion.TenantActualFijo(_tenantDeLaPrevia))
            .Handle(new(_plantilla.Id, alta is null ? requisito ?? _seguroDelCentro.Id : Guid.Empty, version ?? _plantilla.Version)
            {
                AltaEspecifica = alta,
                AmbitoDelAlta = ambito
            }, CancellationToken.None);

    private Task<ReclamacionRequisitosInboundDto> Consultar(IAutorizacionInbound? puerta = null, AlcanceDatosServiceFalso? alcance = null) =>
        Pedir(Dia, puerta, alcance);

    // Con dia nulo la peticion usa el dia de negocio del flujo: el del reloj fijado.
    private async Task<ReclamacionRequisitosInboundDto> Pedir(
        DateOnly? dia, IAutorizacionInbound? puerta = null, AlcanceDatosServiceFalso? alcance = null,
        ModoAvisosVencimientoInbound modo = ModoAvisosVencimientoInbound.OlasDelDia)
    {
        using var reloj = DiaDeNegocio.FijarRelojEnEsteFlujo(new RelojFijo(Ahora));
        var handler = CrearHandler(new MediatorFalso { Respuesta = true }, puerta, alcance);
        return await handler.Handle(new ObtenerReclamacionRequisitosInboundQuery(dia, modo), CancellationToken.None)
            ?? throw new InvalidOperationException("Con línea Inbound vigente se esperaba una reclamación.");
    }

    private ObtenerReclamacionRequisitosInboundQueryHandler CrearHandler(
        MediatorFalso mediador, IAutorizacionInbound? puerta = null, AlcanceDatosServiceFalso? alcance = null,
        IInvalidadorAlcance? invalidador = null) =>
        new(
            _contratos, new EvidenciasQueryContextFalso(_evidencias), new PendientesValidacionQueryContextFalso(_subidos),
            new VeredictosFalsos(_veredictos), _plantillasConsulta, _tipos,
            _empresas, alcance ?? new AlcanceDatosServiceFalso(),
            puerta ?? new AutorizacionInboundQuePermite(), new UsuarioLecturaInboundFalso(), mediador,
            invalidador ?? new InvalidadorAlcanceInerte(), _registro, new RelojFijo(Ahora));

    private sealed class ActorPrevia(ActorAuditoria actor) : IActorAuditoria
    {
        public Task<ActorAuditoria> ObtenerAsync() => Task.FromResult(actor);
        public ActorAuditoria? ObtenerSiYaEstaResuelto() => actor;
    }

    private Task<PreviaAportacionAsistidaDto?> Preparar(ObtenerPreviaAportacionAsistidaQuery consulta,
        Guid? real = null, bool linea = true) =>
        new ObtenerPreviaAportacionAsistidaQueryHandler(
            _contratos, new EvidenciasQueryContextFalso(_evidencias), new PendientesValidacionQueryContextFalso(_subidos),
            new VeredictosFalsos(_veredictos), _plantillasConsulta, _tipos, new AlcanceDatosServiceFalso(),
            new AutorizacionInboundQuePermite(), new MediatorFalso { Respuesta = linea }, new InvalidadorAlcanceInerte(),
            new CurrentUserServiceFalso(_usuario), new ActorPrevia(ActorAuditoria.Normal(real ?? _usuario)), new RelojFijo(Ahora))
            .Handle(consulta, default);

    [Fact]
    public async Task La_previa_asistida_distingue_la_cola_de_la_falta_de_datos_y_exige_el_vinculo_y_el_actor()
    {
        var consulta = new ObtenerPreviaAportacionAsistidaQuery(_contrato.Id, _montajes.Id, _seguro.Id);
        (await Preparar(consulta, Guid.NewGuid())).Should().BeNull();
        (await Preparar(consulta, linea: false)).Should().BeNull();
        (await Preparar(consulta with { EmpresaContratistaId = Guid.NewGuid() })).Should().BeNull();
        (await Preparar(consulta))!.Situacion.Should().Be(SituacionAportacionAsistida.ComprobarOriginal);
        Subido(null, _seguro);
        (await Preparar(consulta))!.Situacion.Should().Be(SituacionAportacionAsistida.RevisarCola);
        Dar(null, "Montajes", _seguro, Dia, venc: Dia.AddDays(10));
        (await Preparar(consulta)).Should().BeNull();
    }

    [Fact]
    public async Task La_previa_asistida_excluye_salud_y_trabajadores_sin_evidencia_visible()
    {
        var trabajador = Guid.NewGuid();
        var consulta = new ObtenerPreviaAportacionAsistidaQuery(_contrato.Id, _montajes.Id, _formacion.Id, trabajador);
        (await Preparar(consulta)).Should().BeNull();
        Dar(trabajador, "Pilar", _formacion, Dia.AddYears(-2));
        (await Preparar(consulta))!.TrabajadorOrigenId.Should().Be(trabajador);
        var aptitud = Tipo("Reconocimiento médico", AmbitoAplicacion.Trabajador, GrupoTipoDocumento.VigilanciaDeLaSalud,
            SensibilidadDocumental.CategoriaEspecialSalud);
        Requisito(_plantilla, aptitud, ModoVigenciaRequisito.Fija, 12);
        (await Preparar(consulta with { TipoDocumentoId = aptitud.Id })).Should().BeNull();
        var otro = Guid.NewGuid();
        Dar(otro, "Luis", aptitud, Dia);
        (await Preparar(consulta with { TrabajadorOrigenId = otro })).Should().BeNull();
    }

    [Fact]
    public async Task La_previa_no_arrastra_una_entrada_sin_fecha_a_un_reingreso()
    {
        var corte = Ahora.UtcDateTime;
        _subidos.Add(PendienteValidacionInbound.Indexar(new(_contrato.Id, Guid.NewGuid()), null, _seguro.Id, corte.AddDays(-2)));
        AnadirParticipacion(Guid.NewGuid(), Dia.AddDays(-2));
        _contrato.RetirarParticipacion(_montajes.Id, Dia.AddDays(-1), _usuario, corte.AddDays(-1));
        _contrato.AnadirParticipacion(_montajes.Id, Dia, TratamientoRequisitosReingreso.Limpiar, _usuario, corte);
        var consulta = new ObtenerPreviaAportacionAsistidaQuery(_contrato.Id, _montajes.Id, _seguro.Id);
        (await Preparar(consulta))!.Situacion.Should().Be(SituacionAportacionAsistida.ComprobarOriginal);
    }

    private Empresa AnadirParticipacion(Guid tenantTecId, DateOnly? inicio = null)
    {
        var empresa = new Empresa("Cimentaciones Cinca S.A.");
        _empresas.ListaEmpresas.Add(empresa);
        var participacion = _contrato.AnadirParticipacion(empresa.Id, inicio ?? Dia);
        // El disparador de PostgreSQL todavía impide vincular un segundo Tenant TEC. Solo se simula en memoria.
        typeof(ParticipacionContratoAcceso).GetProperty(nameof(ParticipacionContratoAcceso.TenantContratistaId))!
            .SetValue(participacion, tenantTecId);
        return empresa;
    }

    private ContratoAcceso Contrato(Guid centroId, Guid empresaId, Guid? clienteId = null, DateOnly? inicio = null)
    {
        var contrato = ContratoAcceso.Crear(clienteId ?? _cliente, centroId, empresaId, inicio ?? new DateOnly(2026, 1, 1), null, null);
        contrato.VincularTenantContratista(_tenantContratista);
        _contratos.ListaContratos.Add(contrato);
        return contrato;
    }

    private TipoDocumento Tipo(
        string nombre, AmbitoAplicacion ambito, GrupoTipoDocumento grupo,
        SensibilidadDocumental sensibilidad = SensibilidadDocumental.SinDatosPersonales)
    {
        var tipo = new TipoDocumento(nombre, 12, aplicaVencimientoAutomatico: true, orden: 1, ambito, sensibilidad: sensibilidad);
        tipo.EstablecerGrupo(grupo);
        _tipos.ListaTiposDocumento.Add(tipo);
        return tipo;
    }

    private static RequisitoPlantilla Requisito(
        PlantillaRequisitos plantilla, TipoDocumento tipo, ModoVigenciaRequisito modo, int? meses, int? tolerancia = null,
        bool bloquea = true) =>
        plantilla.AnadirRequisito(tipo, requisitoBase: null, new AtributosRequisito(
            plantilla.Tipo == TipoPlantillaRequisitos.ExigenciasClienteEmpresarial ? OrigenRequisito.ExigenciaN3 : OrigenRequisito.PropioTenant,
            modo, meses, tolerancia, bloquea, null, DestinatarioRequisito.Todos, TiposContratacion.Todos, [],
            AmbitoDocumentoRequisito.GeneralTec));

    private EvidenciaInbound Dar(
        Guid? trabajador, string nombre, TipoDocumento tipo, DateOnly emision, ContratoAcceso? contrato = null, DateOnly? venc = null,
        ConclusionAptitud? conclusion = null, Guid? tenantTecId = null)
    {
        var origen = tenantTecId ?? _tenantContratista;
        var evidencia = EvidenciaInbound.Registrar(
            new EvidenciaInbound.Procedencia((contrato ?? _contrato).Id, origen, Guid.NewGuid(), Guid.NewGuid()),
            tipo.Id, new EvidenciaInbound.Sujeto(trabajador, nombre, trabajador is null ? null : "12345678Z"),
            emision, venc, soloConclusionAptitud: conclusion is not null, conclusion,
            new EvidenciaInbound.ArchivoCopiado($"{Guid.NewGuid():N}/copia.pdf", new string('a', 64)),
            _usuario, Ahora.UtcDateTime);
        _evidencias.Add(evidencia);
        if (trabajador is { } trabajadorId)
            _contratos.SembrarAsignacion(contrato ?? _contrato, origen, trabajadorId);
        return evidencia;
    }

    // Un Documento que la Empresa contratista subió y espera veredicto, en el índice B-21 (IN-D7).
    private PendienteValidacionInbound Subido(Guid? trabajador, TipoDocumento? tipo, ContratoAcceso? contrato = null)
    {
        var subido = PendienteValidacionInbound.Indexar(
            new PendienteValidacionInbound.Procedencia((contrato ?? _contrato).Id, Guid.NewGuid()), trabajador, tipo?.Id,
            Ahora.UtcDateTime, subidoEnUtc: Ahora.UtcDateTime);
        _subidos.Add(subido);
        return subido;
    }

    private sealed class VeredictosFalsos(List<VeredictoInbound> decisiones) : IVeredictosInboundQueryContext
    {
        public IQueryable<VeredictoInbound> VeredictosInbound => new TestAsyncQueryable<VeredictoInbound>(decisiones.AsQueryable());
    }

    private sealed class PendientesValidacionQueryContextFalso(List<PendienteValidacionInbound> subidos)
        : IPendientesValidacionInboundQueryContext
    {
        public IQueryable<PendienteValidacionInbound> PendientesValidacionInbound =>
            new TestAsyncQueryable<PendienteValidacionInbound>(subidos.AsQueryable());
    }
    private sealed class EvidenciasQueryContextFalso(List<EvidenciaInbound> evidencias) : IEvidenciasInboundQueryContext
    {
        public IQueryable<EvidenciaInbound> EvidenciasInbound => new TestAsyncQueryable<EvidenciaInbound>(evidencias.AsQueryable());
    }

    private sealed class AutorizacionInboundSoloCon(CapacidadInbound concedida) : IAutorizacionInbound
    {
        public Task<bool> TieneAsync(CapacidadInbound capacidad, CancellationToken cancellationToken) =>
            Task.FromResult(capacidad == concedida);
    }

    private sealed class RelojFijo(DateTimeOffset ahora) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => ahora;
    }
}
