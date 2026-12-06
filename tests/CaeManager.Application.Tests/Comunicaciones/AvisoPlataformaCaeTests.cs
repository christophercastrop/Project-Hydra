using CaeManager.Application.Comunicaciones.Deteccion;
using CaeManager.Application.Documentos.Commands.MarcarAcreditacionRechazada;
using CaeManager.Domain.Common;
using CaeManager.Domain.Comunicaciones;
using CaeManager.Domain.Documentos;
using CaeManager.Domain.Integraciones;
using FluentAssertions;

namespace CaeManager.Application.Tests.Comunicaciones;

public class AvisoPlataformaCaeTests
{
    private const string AsuntoRechazo = "Documento rechazado";
    private const string Documento = "A1";
    private const string Trabajador = "Persona de prueba 01";
    private const string Centro = "Centro simulado 01";
    private const string Motivo = "Corresponde a otro empleado";
    private const string Cuerpo = $"Documento: {Documento}\nTrabajador: {Trabajador}\nCentro: {Centro}\nMotivo: {Motivo}";
    private readonly ProveedorPlataformaCae _eGestiona = new("egestiona", "eGestiona");
    private readonly Guid _tenantId = Guid.NewGuid();

    [Fact]
    public void Requiere_clasificacion_automatica_y_un_identificador_de_proveedor_valido()
    {
        var mensajeId = Guid.NewGuid();

        AvisoPlataformaCae.Analizar(null, _eGestiona, AsuntoRechazo, Cuerpo).Should().BeNull();
        AvisoPlataformaCae.Analizar(new(mensajeId, false, _eGestiona.Id), _eGestiona, AsuntoRechazo, Cuerpo).Should().BeNull();
        AvisoPlataformaCae.Analizar(new(mensajeId, true, null), _eGestiona, AsuntoRechazo, Cuerpo).Should().BeNull();
        AvisoPlataformaCae.Analizar(new(mensajeId, true, Guid.Empty), _eGestiona, AsuntoRechazo, Cuerpo).Should().BeNull();
    }

    [Theory]
    [InlineData(MotivoRuidoMensaje.ResumenSinCambios, null, "Documentos pendientes: 2")]
    [InlineData(MotivoRuidoMensaje.Ninguno, "Documento pendiente de validar", Cuerpo)]
    public void Conserva_el_mensaje_y_su_Tenant_propietario_en_un_aviso_sin_rechazo(
        MotivoRuidoMensaje motivo, string? asunto, string cuerpo)
    {
        var clasificacion = CrearClasificacion(motivo);

        var aviso = AvisoPlataformaCae.Analizar(clasificacion, _eGestiona, asunto, cuerpo);

        Assert.NotNull(aviso);
        aviso.MensajeId.Should().Be(clasificacion.MensajeId);
        aviso.TenantId.Should().Be(_tenantId);
        aviso.ProveedorPlataformaCaeId.Should().Be(_eGestiona.Id);
        aviso.Rechazo.Should().BeNull();
        aviso.ProponerRechazo([CrearCandidata()]).Should().BeNull();
    }

    [Fact]
    public void Solo_usa_el_parser_para_el_proveedor_eGestiona_de_la_clasificacion()
    {
        var otraPlataforma = new ProveedorPlataformaCae("plataforma-simulada", "Plataforma simulada");
        var clasificacion = new ClasificacionRuidoMensaje(Guid.NewGuid(), true, otraPlataforma.Id);

        foreach (var proveedor in new[] { otraPlataforma, _eGestiona, null })
        {
            var aviso = AvisoPlataformaCae.Analizar(clasificacion, proveedor, AsuntoRechazo, Cuerpo);

            Assert.NotNull(aviso);
            aviso.ProveedorPlataformaCaeId.Should().Be(otraPlataforma.Id);
            aviso.Rechazo.Should().BeNull();
        }
    }

    [Theory]
    [InlineData(AsuntoRechazo, Cuerpo)]
    [InlineData(null, "Estado: Rechazado\n" + Cuerpo)]
    public void Una_acreditacion_univoca_genera_el_comando_solo_al_confirmar(string? asunto, string cuerpo)
    {
        var aviso = AnalizarAviso(cuerpo, asunto);
        var candidata = CrearCandidata();

        var propuesta = aviso.ProponerRechazo([
            candidata with { AcreditacionId = Guid.NewGuid(), CentroEnPlataforma = "Centro simulado 02" }, candidata, candidata]);

        Assert.NotNull(propuesta);
        propuesta.UsuarioConfirmanteId.Should().BeNull();
        propuesta.CrearComando().Should().BeNull();
        Assert.Throws<ArgumentException>(() => propuesta.ConfirmarPor(Guid.Empty)).ParamName.Should().Be("usuarioId");

        var usuarioId = Guid.NewGuid();
        var confirmada = propuesta.ConfirmarPor(usuarioId);

        confirmada.UsuarioConfirmanteId.Should().Be(usuarioId);
        confirmada.CrearComando().Should().Be(
            new MarcarAcreditacionRechazadaCommand(candidata.AcreditacionId, CausaRechazoAcreditacion.DocumentoEquivocado, Motivo));
        propuesta.CrearComando().Should().BeNull();
    }

    [Fact]
    public void Ignora_una_acreditacion_homonima_de_otro_Tenant_propietario()
    {
        var aviso = AnalizarAviso(Cuerpo);
        var candidata = CrearCandidata();
        var homonima = candidata with { AcreditacionId = Guid.NewGuid(), TenantId = Guid.NewGuid() };

        aviso.ProponerRechazo([homonima]).Should().BeNull();

        var propuesta = aviso.ProponerRechazo([homonima, candidata]);
        Assert.NotNull(propuesta);
        propuesta.AcreditacionId.Should().Be(candidata.AcreditacionId);
    }

    [Fact]
    public void No_propone_rechazos_si_la_clasificacion_carece_de_Tenant_propietario()
    {
        var clasificacion = new ClasificacionRuidoMensaje(Guid.NewGuid(), true, _eGestiona.Id);
        var aviso = AvisoPlataformaCae.Analizar(clasificacion, _eGestiona, AsuntoRechazo, Cuerpo);

        Assert.NotNull(aviso);
        aviso.Rechazo.Should().NotBeNull();
        aviso.ProponerRechazo([CrearCandidata() with { TenantId = Guid.Empty }]).Should().BeNull();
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

    private AvisoPlataformaCae AnalizarAviso(string cuerpo, string? asunto = AsuntoRechazo)
    {
        var aviso = AvisoPlataformaCae.Analizar(CrearClasificacion(), _eGestiona, asunto, cuerpo);
        Assert.NotNull(aviso);
        return aviso;
    }

    private ClasificacionRuidoMensaje CrearClasificacion(MotivoRuidoMensaje motivo = MotivoRuidoMensaje.Ninguno)
    {
        var clasificacion = new ClasificacionRuidoMensaje(Guid.NewGuid(), true, _eGestiona.Id, motivo);
        typeof(EntidadConTenant).GetProperty(nameof(EntidadConTenant.TenantId))!.SetValue(clasificacion, _tenantId);
        return clasificacion;
    }

    private AcreditacionCandidataEGestiona CrearCandidata() => new(Guid.NewGuid(), _tenantId, _eGestiona.Id, Trabajador, Documento, Centro);
}
