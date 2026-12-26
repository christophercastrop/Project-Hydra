using System.Security.Cryptography;
using CaeManager.Application.Common;
using CaeManager.Application.Inbound.ContratosAcceso.EvidenciasInbound;
using CaeManager.Domain.Common;
using CaeManager.Domain.Inbound.EvidenciasInbound;
using FluentAssertions;
using MediatR;

namespace CaeManager.Application.Tests.Inbound.ContratosAcceso;

/// <summary>B-22: cada veredicto vencido se materializa por separado, con los dobles de <see cref="EvidenciasInboundTests"/>.</summary>
public partial class EvidenciasInboundTests
{
    public static TheoryData<Exception> FallosDelArchivo => new()
    {
        new InvalidDataException("El archivo no supera la verificación de integridad."),
        new CryptographicException("clave no disponible"),
        new IOException("lectura interrumpida"),
        new UnauthorizedAccessException("sin permiso sobre el archivo")
    };

    [Theory]
    [MemberData(nameof(FallosDelArchivo))]
    public async Task Un_fallo_al_leer_un_archivo_deja_su_veredicto_en_ventana_y_se_aplican_los_demas(Exception fallo)
    {
        var primero = VeredictoVencidoDeOtroDocumento(Ahora.AddSeconds(-40));
        var segundo = VeredictoEnVentana(Ahora.AddSeconds(-30));
        var tercero = VeredictoVencidoDeOtroDocumento(Ahora.AddSeconds(-20));
        var registro = new RegistroConFallo(primero.Id, fallo, Registrar(usuario: Gestor(), reloj: new RelojFijo(Ahora)));

        var resultado = await Materializar(Ahora, registrar: registro).Handle(new MaterializarVeredictosInboundCommand(), CancellationToken.None);

        resultado.Valor.Should().Be(2);
        primero.Estado.Should().Be(EstadoVeredictoInbound.EnVentana, "el fallo puede ser pasajero y descartar no tiene vuelta atrás");
        primero.EvidenciaId.Should().BeNull();
        segundo.Estado.Should().Be(EstadoVeredictoInbound.Materializado);
        tercero.Estado.Should().Be(EstadoVeredictoInbound.Materializado);
        _repositorio.Agregadas.Select(e => e.DocumentoOrigenId).Should().Equal(segundo.DocumentoOrigenId, tercero.DocumentoOrigenId);
        _descarte.Veces.Should().Be(1, "lo que dejara a medias no puede viajar en el guardado del siguiente");
    }

    [Fact]
    public async Task El_veredicto_con_fallo_se_aplica_en_la_siguiente_lectura_si_el_archivo_vuelve_a_leerse()
    {
        var veredicto = VeredictoEnVentana(Ahora.AddSeconds(-11));
        var registro = new RegistroConFallo(veredicto.Id, new IOException("lectura interrumpida"), Registrar(usuario: Gestor(), reloj: new RelojFijo(Ahora)));

        var conFallo = await Materializar(Ahora, registrar: registro).Handle(new MaterializarVeredictosInboundCommand(), CancellationToken.None);
        var despues = await Materializar(Ahora).Handle(new MaterializarVeredictosInboundCommand(), CancellationToken.None);

        (conFallo.Valor, despues.Valor).Should().Be((0, 1));
        veredicto.Estado.Should().Be(EstadoVeredictoInbound.Materializado);
    }

    public static TheoryData<Exception> FallosQueNoSonDelArchivo => new()
    {
        new OperationCanceledException(),
        new PresupuestoMemoriaAgotadoException(),
        new InvalidOperationException("ajeno al archivo")
    };

    [Theory]
    [MemberData(nameof(FallosQueNoSonDelArchivo))]
    public async Task Los_fallos_que_no_son_de_un_archivo_se_propagan_y_no_se_sigue(Exception fallo)
    {
        var primero = VeredictoVencidoDeOtroDocumento(Ahora.AddSeconds(-40));
        var segundo = VeredictoEnVentana(Ahora.AddSeconds(-30));
        var registro = new RegistroConFallo(primero.Id, fallo, Registrar(usuario: Gestor(), reloj: new RelojFijo(Ahora)));

        var materializar = () => Materializar(Ahora, registrar: registro).Handle(new MaterializarVeredictosInboundCommand(), CancellationToken.None);

        (await materializar.Should().ThrowAsync<Exception>()).Which.Should().BeSameAs(fallo);
        segundo.Estado.Should().Be(EstadoVeredictoInbound.EnVentana);
        _descarte.Veces.Should().Be(0);
    }

    private VeredictoInbound VeredictoVencidoDeOtroDocumento(DateTimeOffset registradoEn)
    {
        var documento = Guid.NewGuid();
        _lector.Documentos.Add(Documento(documento, soloConclusion: false));
        var objeto = new VeredictoInbound.Objeto(_contrato.Id, _tenantContratista, documento, HuellaDelContenido,
            _tipoFormacion.Id, FechasDelOriginal.Emision, FechasDelOriginal.Vencimiento);
        var veredicto = VeredictoInbound.Validar(objeto, ViaVeredictoInbound.Manual, _gestor, registradoEn.UtcDateTime);
        _veredictos.Lista.Add(veredicto);
        return veredicto;
    }

    // El registro real, salvo para un veredicto, cuyo archivo falla al abrirse.
    private sealed class RegistroConFallo(Guid veredictoId, Exception fallo, IRequestHandler<RegistrarEvidenciaInboundCommand, Result<Guid>> interno)
        : IRequestHandler<RegistrarEvidenciaInboundCommand, Result<Guid>>
    {
        public Task<Result<Guid>> Handle(RegistrarEvidenciaInboundCommand request, CancellationToken cancellationToken) =>
            request.VeredictoId == veredictoId ? Task.FromException<Result<Guid>>(fallo) : interno.Handle(request, cancellationToken);
    }
}
