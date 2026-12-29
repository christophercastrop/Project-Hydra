using CaeManager.Application.Inbound.AutorizacionesLectura;
using CaeManager.Application.Inbound.AutorizacionesLectura.Queries.ObtenerRequerimientosTec;
using CaeManager.Domain.Documentos;
using CaeManager.Domain.Inbound.ContratosAcceso;
using FluentAssertions;
using Xunit;

namespace CaeManager.Application.Tests.Inbound.AutorizacionesLectura;

// Un documento hecho para otro Tenant TCE no llega al de este contrato: no cubre su requerimiento ni lo sustituye la subida.
public partial class ObtenerRequerimientosTecQueryTests
{
    [Fact]
    public void Solo_se_admite_un_general_si_hay_niveles_y_todos_lo_permiten()
    {
        CriterioSubidaRequerimientoTec.AdmiteDocumentoGeneral([]).Should().BeFalse();
        CriterioSubidaRequerimientoTec.AdmiteDocumentoGeneral(["GeneralTec", "GeneralTec"]).Should().BeTrue();
        foreach (var ambito in new[] { "EspecificoTce", "EspecificoCentro", "", "GeneralTec ", "Desconocido" })
        {
            CriterioSubidaRequerimientoTec.AdmiteDocumentoGeneral([ambito, "GeneralTec"]).Should().BeFalse();
            CriterioSubidaRequerimientoTec.AdmiteDocumentoGeneral(["GeneralTec", ambito]).Should().BeFalse();
        }
    }

    private ObtenerRequerimientosTecQueryHandler HandlerParaOtro(params (Guid Contrato, Documento Documento)[] paraOtro) =>
        Handler(new(_requisitos, _tenantTce) { ParaOtro = [.. paraOtro.Select(p => new DocumentoParaOtroTec(p.Contrato, p.Documento.Id))] });

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Un_documento_hecho_para_otro_deja_el_requerimiento_pendiente_de_subir(bool conVeredictos)
    {
        PedirFormacion();
        var deOtro = DocumentoDe(_asignado, _formacion, VigenciaDocumento.NoCaduca);

        var fila = (await Leer(HandlerParaOtro((_contrato, deOtro)), conVeredictos)).Should().ContainSingle().Subject;

        fila.Estado.Should().Be(EstadoRequerimientoTecSinVeredicto.PendienteDeSubir);
        (fila.DocumentosVigentes, fila.EstadoDocumento, fila.OriginalParaCotejo).Should().Be((0, null, null));
        (fila.AdmiteSubida, fila.OtroOriginalVigente).Should().Be((true, false));
        fila.DocumentosParaOtro.Should().Equal(deOtro.Id);
    }

    [Fact]
    public async Task Solo_deja_de_contar_en_el_contrato_que_no_lo_recibe()
    {
        var otroContrato = Guid.NewGuid();
        PedirFormacion();
        _requisitos.Add(Requisito(_formacion.Nombre, contrato: otroContrato));
        Asignar(contrato: otroContrato, trabajadores: [_asignado]);
        var documento = DocumentoDe(_asignado, _formacion, VigenciaDocumento.NoCaduca);

        var filas = await Leer(HandlerParaOtro((otroContrato, documento)));

        filas.Single(f => f.ContratoAccesoId == _contrato).Estado.Should().Be(EstadoRequerimientoTecSinVeredicto.PendienteDeValidar);
        filas.Single(f => f.ContratoAccesoId == otroContrato).Estado.Should().Be(EstadoRequerimientoTecSinVeredicto.PendienteDeSubir);
    }

    [Fact]
    public async Task El_de_este_contrato_cuenta_y_se_puede_sustituir_aunque_haya_otro_hecho_para_otro()
    {
        PedirFormacion();
        var deOtro = DocumentoDe(_asignado, _formacion, VigenciaDocumento.NoCaduca);
        var propio = DocumentoDe(_asignado, _formacion, VigenciaDocumento.VenceEl(_hoy.AddMonths(3)));

        var fila = (await Leer(HandlerParaOtro((_contrato, deOtro)))).Should().ContainSingle().Subject;

        fila.Estado.Should().Be(EstadoRequerimientoTecSinVeredicto.PendienteDeValidar);
        (fila.DocumentosVigentes, fila.DocumentoVencimiento, fila.AdmiteSubida).Should().Be((1, _hoy.AddMonths(3), true));
        fila.OriginalParaCotejo!.DocumentoId.Should().Be(propio.Id);
    }

    [Theory]
    [InlineData(60)]
    [InlineData(-1)]
    public async Task Una_aceptacion_anterior_sigue_contando_y_la_subida_no_sustituye_ese_documento(int diasHastaQueVence)
    {
        var requisito = PedirFormacion();
        var aceptado = DocumentoDe(_asignado, _formacion, VigenciaDocumento.VenceEl(_hoy.AddDays(diasHastaQueVence)));
        Aceptar(requisito, aceptado);

        var fila = (await Leer(HandlerParaOtro((_contrato, aceptado)))).Should().ContainSingle().Subject;

        (fila.Veredicto!.Estado, fila.Veredicto.DocumentoOrigenId).Should().Be((EstadoVeredictoTec.Aceptada, aceptado.Id));
        fila.DocumentoVencimiento.Should().Be(_hoy.AddDays(diasHastaQueVence));
        (fila.DocumentosVigentes, fila.OriginalParaCotejo, fila.AdmiteSubida).Should().Be((0, null, true));
    }

    [Fact]
    public async Task Un_rechazo_anterior_de_un_documento_hecho_para_otro_deja_subir_el_de_este_contrato()
    {
        var requisito = PedirFormacion();
        var rechazado = DocumentoDe(_asignado, _formacion, VigenciaDocumento.NoCaduca);
        Veredicto(requisito, rechazado, EstadoVeredictoTec.Rechazada, Rechazada);

        var fila = (await Leer(HandlerParaOtro((_contrato, rechazado)))).Should().ContainSingle().Subject;

        (fila.Estado, fila.Veredicto).Should().Be((EstadoRequerimientoTecSinVeredicto.PendienteDeSubir, null));
        (fila.DocumentosVigentes, fila.OriginalParaCotejo, fila.AdmiteSubida).Should().Be((0, null, true));
    }

    [Fact]
    public async Task Si_uno_hecho_para_otro_sucede_a_la_aceptada_vencida_el_plan_pide_un_alta()
    {
        var requisito = PedirFormacion();
        var aceptado = DocumentoDe(_asignado, _formacion, VigenciaDocumento.VenceEl(_hoy.AddDays(-1)));
        Aceptar(requisito, aceptado);
        var deOtro = DocumentoDe(_asignado, _formacion, VigenciaDocumento.NoCaduca);
        aceptado.SustituirPor(deOtro, MotivoSustitucionDocumento.Renovacion, DateTime.UtcNow);

        var filas = await HandlerParaOtro((_contrato, deOtro)).Handle(new() { ContratoDelPlanId = _contrato }, default);

        var tarea = ObtenerPlanDocumentalTecQueryHandler.Componer(_contrato, filas, Panorama())!.Sujetos.Single().Requerimientos.Single();
        (tarea.AdmiteSubida, tarea.OriginalParaCorreccion).Should().Be((true, null));
    }
}
