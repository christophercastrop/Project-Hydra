using CaeManager.Application.Inbound.AutorizacionesLectura;
using CaeManager.Application.Inbound.AutorizacionesLectura.Queries.ObtenerRequerimientosTec;
using CaeManager.Domain.Common;
using CaeManager.Domain.Documentos;
using CaeManager.Domain.Inbound.ContratosAcceso;
using FluentAssertions;
using Xunit;

namespace CaeManager.Application.Tests.Inbound.AutorizacionesLectura;

// Un documento registrado solo con sus fechas no es una entrega: el requerimiento sigue pendiente de subir y el archivo sustituye
// a ese registro.
public partial class ObtenerRequerimientosTecQueryTests
{
    private Documento RegistroDe(VigenciaDocumento vigencia)
    {
        var registro = Documento.DeTrabajador(_asignado.Id, _formacion.Id, _hoy.AddMonths(-1), vigencia);
        _documentos.ListaDocumentos.Add(registro);
        return registro;
    }

    private RequisitoTecDto PedirFormacion()
    {
        var requisito = Requisito(_formacion.Nombre);
        _requisitos.Add(requisito);
        Asignar(trabajadores: [_asignado]);
        return requisito;
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Un_registro_sin_archivo_sigue_pendiente_de_subir_con_su_fecha(bool conVeredictos)
    {
        PedirFormacion();
        var registro = RegistroDe(VigenciaDocumento.VenceEl(_hoy.AddMonths(3)));

        var fila = (await Leer(conVeredictos: conVeredictos)).Should().ContainSingle().Subject;

        fila.Estado.Should().Be(EstadoRequerimientoTecSinVeredicto.PendienteDeSubir);
        fila.DocumentoVencimiento.Should().Be(_hoy.AddMonths(3));
        fila.EstadoDocumento.Should().NotBeNull();
        fila.DocumentosVigentes.Should().Be(1);
        fila.AdmiteSubida.Should().BeTrue();
        fila.PendienteDeValidacion.Should().BeNull("sin archivo no espera validación");
        (fila.OriginalParaCotejo?.DocumentoId == registro.Id).Should().Be(conVeredictos);
    }

    [Fact]
    public async Task El_plan_pide_subir_y_ofrece_sustituir_el_registro_sin_archivo()
    {
        PedirFormacion();
        var registro = RegistroDe(VigenciaDocumento.NoCaduca);

        var filas = await Handler().Handle(new() { ContratoDelPlanId = _contrato }, default);

        var tarea = ObtenerPlanDocumentalTecQueryHandler.Componer(_contrato, filas, Panorama())!.Sujetos.Single().Requerimientos.Single();
        tarea.Tarea.Should().Be(TareaDocumentalTec.Subir);
        tarea.AdmiteSubida.Should().BeTrue();
        tarea.OriginalParaCorreccion!.DocumentoId.Should().Be(registro.Id);
        tarea.OriginalParaCorreccion.Fechas.SinArchivo.Should().BeTrue();
        filas.Single().RegistrosSinArchivo.Should().Equal(registro.Id);
    }

    [Theory]
    [InlineData(true, -1)]
    [InlineData(true, 200)]
    [InlineData(false, -1)]
    public async Task Con_una_aceptada_el_plan_sustituye_el_registro_que_la_sucede_o_renueva_la_que_sigue_operativa(
        bool sucedida, int diasHastaQueVence)
    {
        var requisito = PedirFormacion();
        var aceptado = DocumentoDe(_asignado, _formacion, VigenciaDocumento.VenceEl(_hoy.AddDays(diasHastaQueVence)));
        Aceptar(requisito, aceptado);
        var registro = RegistroDe(VigenciaDocumento.VenceEl(_hoy.AddMonths(11)));
        if (sucedida)
            aceptado.SustituirPor(registro, MotivoSustitucionDocumento.Renovacion, DateTime.UtcNow);

        var filas = await Handler().Handle(new() { ContratoDelPlanId = _contrato }, default);

        var tarea = ObtenerPlanDocumentalTecQueryHandler.Componer(_contrato, filas, Panorama())!.Sujetos.Single().Requerimientos.Single();
        tarea.AdmiteSubida.Should().BeTrue();
        tarea.OriginalParaCorreccion!.DocumentoId.Should().Be(sucedida ? registro.Id : aceptado.Id);
    }

    [Fact]
    public async Task Con_un_documento_con_archivo_el_registro_no_cuenta_ni_bloquea()
    {
        PedirFormacion();
        RegistroDe(VigenciaDocumento.VenceEl(_hoy.AddDays(3)));
        var conArchivo = DocumentoDe(_asignado, _formacion, VigenciaDocumento.VenceEl(_hoy.AddMonths(6)));
        RegistroDe(VigenciaDocumento.NoCaduca);

        var fila = (await Leer()).Should().ContainSingle().Subject;

        fila.Estado.Should().Be(EstadoRequerimientoTecSinVeredicto.PendienteDeValidar);
        fila.DocumentosVigentes.Should().Be(1);
        fila.DocumentoVencimiento.Should().Be(_hoy.AddMonths(6));
        fila.AdmiteSubida.Should().BeTrue();
        fila.OriginalParaCotejo!.DocumentoId.Should().Be(conArchivo.Id);
    }

    [Fact]
    public async Task Varios_registros_sin_archivo_dejan_subir_y_se_ofrece_uno()
    {
        PedirFormacion();
        var ids = new[] { RegistroDe(VigenciaDocumento.NoCaduca).Id, RegistroDe(VigenciaDocumento.VenceEl(_hoy.AddMonths(2))).Id };

        var fila = (await Leer()).Should().ContainSingle().Subject;

        fila.Estado.Should().Be(EstadoRequerimientoTecSinVeredicto.PendienteDeSubir);
        fila.DocumentosVigentes.Should().Be(1);
        fila.AdmiteSubida.Should().BeTrue();
        ids.Should().Contain(fila.OriginalParaCotejo!.DocumentoId);
        (await Leer()).Single().OriginalParaCotejo!.DocumentoId.Should().Be(fila.OriginalParaCotejo.DocumentoId, "se ofrece siempre el mismo");
    }

    [Fact]
    public async Task Un_registro_vencido_no_se_ofrece_para_sustituir()
    {
        PedirFormacion();
        RegistroDe(VigenciaDocumento.VenceEl(_hoy.AddDays(-1)));

        var fila = (await Leer()).Should().ContainSingle().Subject;

        fila.Estado.Should().Be(EstadoRequerimientoTecSinVeredicto.PendienteDeSubir);
        (fila.DocumentosVigentes, fila.OriginalParaCotejo).Should().Be((0, null));
    }

    [Theory]
    [InlineData(EstadoVeredictoTec.Aceptada)]
    [InlineData(EstadoVeredictoTec.Rechazada)]
    public async Task Lo_que_el_Tenant_TCE_ya_decidio_no_cambia_aunque_el_original_no_tenga_archivo(EstadoVeredictoTec estado)
    {
        var requisito = PedirFormacion();
        var decidido = RegistroDe(VigenciaDocumento.VenceEl(_hoy.AddMonths(8)));
        Veredicto(requisito, decidido, estado, Validada);

        var fila = (await Leer()).Should().ContainSingle().Subject;

        fila.Estado.Should().Be(EstadoRequerimientoTecSinVeredicto.PendienteDeValidar);
        fila.Veredicto!.Estado.Should().Be(estado);
        fila.Veredicto.DocumentoOrigenId.Should().Be(decidido.Id);
        fila.DocumentosVigentes.Should().Be(1);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task La_aceptada_renovada_solo_con_fechas_sigue_validada_y_la_subida_sustituye_a_ese_registro(bool conOtroRegistro)
    {
        var requisito = PedirFormacion();
        var aceptado = DocumentoDe(_asignado, _formacion, VigenciaDocumento.VenceEl(_hoy.AddDays(-1)));
        Aceptar(requisito, aceptado);
        var registro = RegistroDe(VigenciaDocumento.VenceEl(_hoy.AddMonths(11)));
        aceptado.SustituirPor(registro, MotivoSustitucionDocumento.Renovacion, DateTime.UtcNow);
        if (conOtroRegistro)
            RegistroDe(VigenciaDocumento.NoCaduca);

        var fila = (await Leer()).Should().ContainSingle().Subject;

        fila.Veredicto!.DocumentoOrigenId.Should().Be(aceptado.Id);
        fila.DebeRenovar.Should().BeTrue();
        fila.PendienteDeValidacion.Should().BeNull("sin archivo no hay nada que validar");
        fila.AdmiteSubida.Should().BeTrue();
        fila.OriginalParaCotejo!.DocumentoId.Should().Be(registro.Id);
        fila.OriginalParaCotejo.EsRenovacion.Should().BeTrue();
    }

    [Fact]
    public async Task Tras_un_reingreso_que_rechaza_lo_anterior_un_registro_nuevo_sin_archivo_no_lo_resuelve()
    {
        var requisito = Requisito(_formacion.Nombre) with
        {
            TratamientoReingreso = TratamientoRequisitosReingreso.Rechazar,
            ReingresoEnUtc = DateTime.UtcNow.AddDays(-1)
        };
        _requisitos.Add(requisito);
        Asignar(trabajadores: [_asignado]);
        var registro = RegistroDe(VigenciaDocumento.NoCaduca);

        var fila = (await Leer()).Should().ContainSingle().Subject;

        fila.Estado.Should().Be(EstadoRequerimientoTecSinVeredicto.RechazadoPorReingreso);
        fila.OriginalParaCotejo!.DocumentoId.Should().Be(registro.Id);
    }
}
