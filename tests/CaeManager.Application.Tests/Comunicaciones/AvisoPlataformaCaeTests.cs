using CaeManager.Application.Comunicaciones.Deteccion;
using CaeManager.Application.Documentos.Commands.MarcarAcreditacionRechazada;
using CaeManager.Domain.Comunicaciones;
using CaeManager.Domain.Documentos;
using CaeManager.Domain.Integraciones;
using FluentAssertions;

namespace CaeManager.Application.Tests.Comunicaciones;

public class AvisoPlataformaCaeTests
{
    private const string Asunto = "Documento rechazado";
    private const string Documento = "A1";
    private const string Trabajador = "Persona de prueba 01";
    private const string Centro = "Centro simulado 01";
    private const string Motivo = "Corresponde a otro empleado";
    private const string Cuerpo = $"Documento: {Documento}\nTrabajador: {Trabajador}\nCentro: {Centro}\nMotivo: {Motivo}";
    private readonly ProveedorPlataformaCae _eGestiona = new("egestiona", "eGestiona");

    [Fact]
    public void Requiere_clasificacion_automatica_y_un_identificador_de_proveedor_valido()
    {
        var mensajeId = Guid.NewGuid();

        AvisoPlataformaCae.Analizar(null, _eGestiona, Asunto, Cuerpo).Should().BeNull();
        AvisoPlataformaCae.Analizar(new(mensajeId, false, _eGestiona.Id), _eGestiona, Asunto, Cuerpo).Should().BeNull();
        AvisoPlataformaCae.Analizar(new(mensajeId, true, null), _eGestiona, Asunto, Cuerpo).Should().BeNull();
        AvisoPlataformaCae.Analizar(new(mensajeId, true, Guid.Empty), _eGestiona, Asunto, Cuerpo).Should().BeNull();
    }

    [Fact]
    public void Reconoce_el_aviso_aunque_el_asunto_no_sea_de_rechazo()
    {
        var clasificacion = new ClasificacionRuidoMensaje(Guid.NewGuid(), true, _eGestiona.Id, MotivoRuidoMensaje.ResumenSinCambios);

        var aviso = AvisoPlataformaCae.Analizar(clasificacion, _eGestiona, "Resumen de documentación", Cuerpo);

        Assert.NotNull(aviso);
        aviso.MensajeId.Should().Be(clasificacion.MensajeId);
        aviso.ProveedorPlataformaCaeId.Should().Be(_eGestiona.Id);
        aviso.Rechazo.Should().BeNull();
    }

    [Fact]
    public void Solo_usa_el_parser_para_el_proveedor_eGestiona_de_la_clasificacion()
    {
        var otraPlataforma = new ProveedorPlataformaCae("plataforma-simulada", "Plataforma simulada");
        var clasificacion = new ClasificacionRuidoMensaje(Guid.NewGuid(), true, otraPlataforma.Id);

        foreach (var proveedor in new[] { otraPlataforma, _eGestiona, null })
        {
            var aviso = AvisoPlataformaCae.Analizar(clasificacion, proveedor, Asunto, Cuerpo);

            Assert.NotNull(aviso);
            aviso.ProveedorPlataformaCaeId.Should().Be(otraPlataforma.Id);
            aviso.Rechazo.Should().BeNull();
        }
    }

    [Fact]
    public void Una_acreditacion_univoca_genera_el_comando_solo_al_confirmar()
    {
        var aviso = AnalizarAviso(Cuerpo);
        var candidata = CrearCandidata();

        var propuesta = aviso.ProponerRechazo([
            candidata with { AcreditacionId = Guid.NewGuid(), CentroEnPlataforma = "Centro simulado 02" }, candidata, candidata]);

        Assert.NotNull(propuesta);
        propuesta.CrearComando(confirmadaPorPersona: false).Should().BeNull();
        propuesta.CrearComando(confirmadaPorPersona: true).Should().Be(
            new MarcarAcreditacionRechazadaCommand(candidata.AcreditacionId, CausaRechazoAcreditacion.DocumentoEquivocado, Motivo));
    }

    [Fact]
    public void Exige_coincidencia_exacta_de_plataforma_trabajador_tipo_documental_y_centro()
    {
        var aviso = AnalizarAviso(Cuerpo);
        var candidata = CrearCandidata();

        aviso.ProponerRechazo([
            candidata with { ProveedorPlataformaCaeId = Guid.NewGuid() },
            candidata with { TrabajadorEnPlataforma = "Persona de prueba 010" },
            candidata with { TipoDocumentoEnPlataforma = "A11" },
            candidata with { CentroEnPlataforma = "Centro simulado 010" }
        ]).Should().BeNull();
    }

    [Fact]
    public void Deja_sin_propuesta_un_rechazo_sin_acreditacion_o_con_varias()
    {
        var aviso = AnalizarAviso(Cuerpo);
        var candidata = CrearCandidata();

        aviso.ProponerRechazo([]).Should().BeNull();
        aviso.ProponerRechazo([candidata with { AcreditacionId = Guid.Empty }]).Should().BeNull();
        aviso.ProponerRechazo([candidata, candidata with { AcreditacionId = Guid.NewGuid() }]).Should().BeNull();
    }

    [Theory]
    [InlineData($"Documento: {Documento}\nTrabajador: {Trabajador}\nMotivo: {Motivo}")]
    [InlineData($"Documento: {Documento}\nEmpresa: {Trabajador}\nCentro: {Centro}\nMotivo: {Motivo}")]
    [InlineData($"Documento: {Documento}\nTrabajador: {Trabajador}\nCentro: {Centro}\nMotivo: sólo cubre la grúa")]
    public void Conserva_el_rechazo_sin_propuesta_si_falta_centro_casacion_de_empresa_o_causa(string cuerpo)
    {
        var aviso = AnalizarAviso(cuerpo);

        aviso.Rechazo.Should().NotBeNull();
        aviso.ProponerRechazo([CrearCandidata()]).Should().BeNull();
    }

    private AvisoPlataformaCae AnalizarAviso(string cuerpo)
    {
        var aviso = AvisoPlataformaCae.Analizar(new(Guid.NewGuid(), true, _eGestiona.Id), _eGestiona, Asunto, cuerpo);
        Assert.NotNull(aviso);
        return aviso;
    }

    private AcreditacionCandidataEGestiona CrearCandidata() => new(Guid.NewGuid(), _eGestiona.Id, Trabajador, Documento, Centro);
}
