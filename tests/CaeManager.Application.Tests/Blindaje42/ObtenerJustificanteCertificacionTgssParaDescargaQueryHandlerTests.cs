using CaeManager.Application.Blindaje42.Queries.ObtenerHistorialCertificacionesTgss;
using CaeManager.Application.Blindaje42.Queries.ObtenerJustificanteCertificacionTgssParaDescarga;
using CaeManager.Application.Tests.Auditoria;
using CaeManager.Application.Tests.Clientes;
using CaeManager.Domain.Blindaje42;
using CaeManager.Domain.Common;
using FluentAssertions;
using Xunit;

namespace CaeManager.Application.Tests.Blindaje42;

/// <summary>
/// El justificante lo obtiene quien ya ve la solicitud en el historial, ni más ni menos, y cada entrega queda registrada.
/// </summary>
public class ObtenerJustificanteCertificacionTgssParaDescargaQueryHandlerTests
{
    private static readonly Guid ClienteId = Guid.NewGuid();
    private static readonly Guid EmpresaId = Guid.NewGuid();

    private readonly SolicitudCertificacionTgssRepositorioFalso _repositorio = new();
    private readonly RegistroAccesoDatoSensibleFalso _registro = new();
    private readonly SolicitudCertificacionTgss _solicitud = Solicitud(conJustificante: true);

    public ObtenerJustificanteCertificacionTgssParaDescargaQueryHandlerTests() => _repositorio.Agregar(_solicitud);

    private static SolicitudCertificacionTgss Solicitud(bool conJustificante)
    {
        var hoy = DiaDeNegocio.Hoy();
        var solicitud = new SolicitudCertificacionTgss(EmpresaId, ClienteId, hoy, Guid.NewGuid());
        solicitud.RegistrarRespuesta(ResultadoCertificacionTgss.SinDescubiertos, hoy, Guid.NewGuid());
        if (conJustificante) solicitud.AdjuntarEvidencia("tenant/clave.pdf", "evidencia.pdf");
        return solicitud;
    }

    private Task<JustificanteParaDescargaDto?> PedirAsync(
        AlcanceDatosServiceFalso alcance, Guid? id = null, string? rol = "GestorCae", RegistroAccesoDatoSensibleFalso? registro = null) =>
        new ObtenerJustificanteCertificacionTgssParaDescargaQueryHandler(
                _repositorio, alcance, new CurrentUserServiceFalso(Guid.NewGuid(), rol), registro ?? _registro)
            .Handle(new ObtenerJustificanteCertificacionTgssParaDescargaQuery(id ?? _solicitud.Id), CancellationToken.None);

    private static AlcanceDatosServiceFalso Alcance(bool cliente, bool empresa) => new(
        tieneAccesoTotal: false,
        clienteIdsVisibles: cliente ? [ClienteId] : [Guid.NewGuid()],
        empresaIdsVisibles: empresa ? [EmpresaId] : [Guid.NewGuid()]);

    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public async Task El_justificante_se_entrega_exactamente_cuando_el_historial_ensena_la_solicitud(bool cliente, bool empresa)
    {
        var alcance = Alcance(cliente, empresa);
        var contexto = new Blindaje42QueryContextFalso();
        contexto.ListaSolicitudes.Add(_solicitud);
        var historial = await new ObtenerHistorialCertificacionesTgssQueryHandler(contexto, alcance)
            .Handle(new ObtenerHistorialCertificacionesTgssQuery(EmpresaId, ClienteId), CancellationToken.None);

        var justificante = await PedirAsync(alcance);

        (justificante is not null).Should().Be(historial.Count > 0).And.Be(cliente && empresa);
        _registro.Registrados.Should().HaveCount(cliente && empresa ? 1 : 0, "un intento denegado no es una lectura");
    }

    [Fact]
    public async Task El_Usuario_de_Cliente_obtiene_el_justificante_de_sus_propias_contratistas()
    {
        // Usuario de portal: ve la Empresa para leer, pero no opera sobre ella (alcance de gestión vacío).
        var alcance = new AlcanceDatosServiceFalso(tieneAccesoTotal: false, clienteIdsVisibles: [ClienteId],
            empresaIdsVisibles: [EmpresaId], empresaIdsParaGestion: [], ladoDeGestion: false);

        var justificante = await PedirAsync(alcance, rol: "Cliente");

        justificante.Should().Be(new JustificanteParaDescargaDto("evidencia.pdf", "tenant/clave.pdf"));
        _registro.Registrados.Should().Equal((nameof(SolicitudCertificacionTgss), _solicitud.Id));
    }

    [Fact]
    public async Task Sin_rol_efectivo_no_se_entrega_ni_se_intenta_registrar()
    {
        (await PedirAsync(new AlcanceDatosServiceFalso(), rol: null)).Should().BeNull();
        _registro.Registrados.Should().BeEmpty();
    }

    [Fact]
    public async Task Si_la_lectura_no_se_puede_registrar_no_se_entrega()
    {
        var pedir = () => PedirAsync(new AlcanceDatosServiceFalso(), registro: new RegistroAccesoDatoSensibleFalso(falla: true));

        await pedir.Should().ThrowAsync<InvalidOperationException>();
    }

    [Fact]
    public async Task Una_solicitud_sin_justificante_y_un_Id_que_no_existe_no_devuelven_nada()
    {
        var sinJustificante = Solicitud(conJustificante: false);
        _repositorio.Agregar(sinJustificante);

        (await PedirAsync(new AlcanceDatosServiceFalso(), sinJustificante.Id)).Should().BeNull();
        (await PedirAsync(new AlcanceDatosServiceFalso(), Guid.NewGuid())).Should().BeNull();
        _registro.Registrados.Should().BeEmpty();
    }
}
