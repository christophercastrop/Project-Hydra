using CaeManager.Application.Inbound.AutorizacionesLectura;
using CaeManager.Application.Inbound.AutorizacionesLectura.Queries.ObtenerRequerimientosTec;
using CaeManager.Domain.Common;
using CaeManager.Domain.Documentos;
using CaeManager.Domain.Inbound.ContratosAcceso;
using FluentAssertions;
using Xunit;

namespace CaeManager.Application.Tests.Inbound.AutorizacionesLectura;

// Con el Centro de baja no se pide nada nuevo; lo entregado y lo decidido se sigue consultando.
public partial class ObtenerRequerimientosTecQueryTests
{
    private RequisitoTecDto PedirEnCentroEliminado(TratamientoRequisitosReingreso? reingreso = null)
    {
        var requisito = Requisito(_formacion.Nombre) with
        {
            CentroEliminado = true,
            TratamientoReingreso = reingreso,
            ReingresoEnUtc = reingreso is null ? null : DateTime.UtcNow,
        };
        _requisitos.Add(requisito);
        Asignar(trabajadores: [_asignado]);
        return requisito;
    }

    private async Task<TareaRequerimientoTecDto> TareaDelPlan()
    {
        var filas = await Handler().Handle(new() { ContratoDelPlanId = _contrato }, default);
        return ObtenerPlanDocumentalTecQueryHandler.Componer(_contrato, filas, Panorama())!.Sujetos.Single().Requerimientos.Single();
    }

    [Theory]
    [InlineData("nada")]
    [InlineData("registro sin archivo")]
    [InlineData("vencido")]
    [InlineData("reingreso")]
    public async Task Con_el_Centro_de_baja_no_se_pide_lo_que_falta_y_otro_contrato_lo_sigue_pidiendo(string caso)
    {
        if (caso == "registro sin archivo")
            RegistroDe(VigenciaDocumento.NoCaduca);
        else if (caso == "vencido")
            DocumentoDe(_asignado, _formacion, VigenciaDocumento.VenceEl(_hoy.AddDays(-1)));
        var requisito = PedirEnCentroEliminado(caso == "reingreso" ? TratamientoRequisitosReingreso.Rechazar : null);
        var otro = requisito with { ContratoAccesoId = Guid.NewGuid(), CentroId = Guid.NewGuid(), CentroEliminado = false };
        _requisitos.Add(otro);
        Asignar(otro.ContratoAccesoId, otro.CentroId, trabajadores: [_asignado]);

        var fila = (await Leer()).Should().ContainSingle().Subject;

        fila.ContratoAccesoId.Should().Be(otro.ContratoAccesoId);
        fila.AdmiteSubida.Should().BeTrue();
        fila.CentroEliminado.Should().BeFalse();
    }

    [Theory]
    [InlineData(null, 6, TareaDocumentalTec.GuardadoSinEntrega)]
    [InlineData(EstadoVeredictoTec.Rechazada, 6, TareaDocumentalTec.GuardadoSinEntrega)]
    [InlineData(EstadoVeredictoTec.Aceptada, 6, TareaDocumentalTec.Validado)]
    [InlineData(EstadoVeredictoTec.Aceptada, -1, TareaDocumentalTec.Validado)]
    public async Task Con_el_Centro_de_baja_lo_entregado_se_consulta_sin_admitir_otra_subida(
        EstadoVeredictoTec? decision, int meses, TareaDocumentalTec enElPlan)
    {
        var requisito = PedirEnCentroEliminado();
        var documento = DocumentoDe(_asignado, _formacion, VigenciaDocumento.VenceEl(_hoy.AddMonths(meses)));
        if (decision is { } d)
            Veredicto(requisito, documento, d, Validada, d == EstadoVeredictoTec.Rechazada ? "No se lee" : null);

        var fila = (await Leer()).Should().ContainSingle().Subject;

        fila.CentroEliminado.Should().BeTrue();
        fila.AdmiteSubida.Should().BeFalse();
        fila.OriginalParaCotejo.Should().BeNull();
        fila.ProblemaTipoPropio.Should().BeNull();
        fila.Veredicto?.Estado.Should().Be(decision);
        fila.Veredicto?.MotivoRechazo.Should().Be(decision == EstadoVeredictoTec.Rechazada ? "No se lee" : null);
        var tarea = await TareaDelPlan();
        tarea.Tarea.Should().Be(enElPlan);
        tarea.AdmiteSubida.Should().BeFalse();
        tarea.OriginalParaCorreccion.Should().BeNull();
    }

    [Fact]
    public async Task Con_el_Centro_de_baja_el_historial_conserva_los_tipos_que_ya_lo_admitian()
    {
        var general = PedirEnCentroEliminado();
        var especifico = Requisito(_formacion.Nombre, ambito: "EspecificoCentro") with { CentroEliminado = true };
        var ausente = Requisito("Tipo que no está en el catálogo") with { CentroEliminado = true };
        _requisitos.AddRange([especifico, ausente]);

        var filas = await Leer(conVeredictos: false);

        filas.Should().HaveCount(3).And.OnlyContain(f => f.CentroEliminado && !f.AdmiteSubida);
        var porTipo = filas.ToDictionary(f => f.TipoDocumentoId);
        porTipo[general.TipoDocumentoId].HistorialSinSubida.Should().BeTrue();
        porTipo[general.TipoDocumentoId].DestinoPropuesto.Should().BeNull();
        porTipo[especifico.TipoDocumentoId].HistorialSinSubida.Should().BeTrue();
        porTipo[especifico.TipoDocumentoId].DestinoPropuesto.Should().Be(new DestinatarioDocumento(_tenantTce, _centro));
        porTipo[ausente.TipoDocumentoId].HistorialSinSubida.Should().BeFalse();
    }

    [Fact]
    public async Task Con_el_Centro_de_baja_un_ambito_desconocido_no_abre_el_historial_general()
    {
        var requisito = PedirEnCentroEliminado();
        _requisitos[0] = requisito with { AmbitoDocumento = "Desconocido" };

        var fila = (await Leer(conVeredictos: false)).Should().ContainSingle().Which;

        fila.AdmiteSubida.Should().BeFalse();
        fila.HistorialSinSubida.Should().BeFalse();
    }
}
