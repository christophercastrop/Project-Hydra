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

    [Theory]
    [InlineData("GeneralTec", "EspecificoTce", false)]
    [InlineData("EspecificoTce", "EspecificoCentro", true)]
    [InlineData("EspecificoCentro", "GeneralTec", true)]
    public void La_subida_conserva_el_destino_mas_estrecho_sin_depender_del_orden(string uno, string dos, bool deCentro)
    {
        foreach (var niveles in new[] { new[] { uno, dos }, new[] { dos, uno } })
        {
            CriterioSubidaRequerimientoTec.ResolverDestinatario(niveles, _tenantTce, _centro, out var destino).Should().BeTrue();
            destino.Should().Be(new DestinatarioDocumento(_tenantTce, deCentro ? _centro : null));
            CriterioSubidaRequerimientoTec.ResolverDestinatario(niveles, Guid.Empty, _centro, out _).Should().BeFalse();
            CriterioSubidaRequerimientoTec.ResolverDestinatario(niveles, _tenantTce, Guid.Empty, out _).Should().BeFalse();
        }
    }

    [Theory]
    [InlineData("EspecificoCentro", true)]
    [InlineData("EspecificoCentro", false)]
    [InlineData("EspecificoTce", true)]
    [InlineData("EspecificoTce", false)]
    public async Task El_original_que_cubre_la_fila_y_el_que_se_sustituye_respetan_el_destinatario(string ambito, bool conVeredictos)
    {
        _requisitos.Add(Requisito(_formacion.Nombre, ambito: ambito));
        Asignar(trabajadores: [_asignado]);
        DocumentoDe(_asignado, _formacion, VigenciaDocumento.NoCaduca);
        Documento Especifico(Guid tenant, Guid? centro)
        {
            var d = Documento.DeTrabajador(_asignado.Id, _formacion.Id, _hoy, VigenciaDocumento.NoCaduca,
                "original", destinatario: new(tenant, centro));
            _documentos.ListaDocumentos.Add(d);
            return d;
        }

        Especifico(Guid.NewGuid(), _centro);
        Especifico(_tenantTce, Guid.NewGuid());
        var delTenant = Especifico(_tenantTce, null);
        (await Leer(conVeredictos: conVeredictos)).Single().DocumentosVigentes.Should().Be(ambito == "EspecificoTce" ? 1 : 0);
        var delCentro = Especifico(_tenantTce, _centro);
        (await Leer(conVeredictos: conVeredictos)).Single().DocumentosVigentes.Should().Be(ambito == "EspecificoTce" ? 2 : 1);
        var originales = _documentos.ListaDocumentos.AsQueryable();
        originales.ParaSustitucionInbound(new(_tenantTce, _centro)).Should().ContainSingle().Which.Should().BeSameAs(delCentro);
        originales.ParaSustitucionInbound(new(_tenantTce)).Should().ContainSingle().Which.Should().BeSameAs(delTenant);
        originales.ParaSustitucionInbound(null).Should().ContainSingle().Which.Destinatario.Should().BeNull();
    }

    [Fact]
    public async Task El_general_aceptado_solo_acredita_el_nivel_que_ya_lo_pedia_y_nunca_se_sustituye_por_el_especifico()
    {
        var nivel = Requisito(_formacion.Nombre, ambito: "EspecificoCentro");
        _requisitos.Add(nivel);
        Asignar(trabajadores: [_asignado]);
        var general = DocumentoDe(_asignado, _formacion, VigenciaDocumento.NoCaduca);
        Aceptar(nivel, general);
        (await Leer()).Single().Veredicto.Should().BeNull();
        _veredictos.GeneralesAdmitidos[(_contrato, general.Id)] = [nivel.RequisitoId];
        var fila = (await Leer()).Single();
        fila.Veredicto!.Estado.Should().Be(EstadoVeredictoTec.Aceptada);
        fila.OriginalParaCotejo.Should().BeNull();
        (await Leer(conVeredictos: false)).Single().Veredicto.Should().BeNull();
        _veredictos.Reservadas.Add((_contrato, general.Id));
        (await Leer()).Single().Veredicto.Should().BeNull();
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
