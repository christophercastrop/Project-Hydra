using FluentAssertions;
using CaeManager.Application.Common;
using CaeManager.Application.DependencyInjection;
using CaeManager.Application.Documentos;
using CaeManager.Application.Documentos.Acreditacion;
using CaeManager.Application.Documentos.Commands.MarcarAcreditacionAceptada;
using CaeManager.Application.Documentos.Commands.MarcarAcreditacionSubida;
using CaeManager.Application.Tests.Clientes;
using CaeManager.Domain.Common;
using CaeManager.Domain.Documentos;
using Microsoft.Extensions.DependencyInjection;

namespace CaeManager.Application.Tests.Documentos;

public class HistorialDeAcreditacionBehaviorTests
{
    [Fact]
    public void Va_en_la_tuberia_despues_de_validar()
    {
        var servicios = new ServiceCollection();
        servicios.AddApplication();
        var tuberia = servicios
            .Where(s => s.ServiceType == typeof(MediatR.IPipelineBehavior<,>))
            .Select(s => s.ImplementationType)
            .ToList();

        tuberia.IndexOf(typeof(HistorialDeAcreditacionBehavior<,>))
            .Should().BeGreaterThan(tuberia.IndexOf(typeof(CaeManager.Application.Common.ValidationBehavior<,>)))
            .And.BeGreaterThan(0);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Lo_guardado_se_confirma_solo_si_al_terminar_el_documento_sigue_siendo_el_vigente(bool sustituidoEntreMedias)
    {
        var (comprobacion, transaccion, documento, acreditacion) = Montar();
        var orden = new MarcarAcreditacionSubidaCommand(acreditacion.Id, acreditacion.Version);

        var resultado = await comprobacion.Handle(orden, _ =>
        {
            if (sustituidoEntreMedias) Sustituir(documento);
            return Task.FromResult(Result.Exito());
        }, CancellationToken.None);

        resultado.EsExitoso.Should().Be(!sustituidoEntreMedias);
        transaccion.Confirmadas.Should().Be(sustituidoEntreMedias ? 0 : 1);
        transaccion.Deshechas.Should().Be(sustituidoEntreMedias ? 1 : 0);
        if (sustituidoEntreMedias)
            resultado.Error.Codigo.Should().Be(DocumentoEnHistorial.Codigo);
    }

    [Fact]
    public async Task Una_orden_con_valor_de_vuelta_tambien_responde_el_historial()
    {
        var documento = Documento.DeTrabajador(Guid.NewGuid(), Guid.NewGuid(), new DateOnly(2026, 1, 1), VigenciaDocumento.NoCaduca);
        var acreditacion = new AcreditacionDocumentoPlataforma(documento.Id, Guid.NewGuid());
        var comprobacion = Comprobacion<MarcarAcreditacionAceptadaCommand, Result<int>>(documento, acreditacion, new TransaccionDeComandoFalsa());
        Sustituir(documento);

        var resultado = await comprobacion.Handle(
            new MarcarAcreditacionAceptadaCommand(acreditacion.Id, VigenciaEnPlataforma.SinConfirmar, acreditacion.Version),
            _ => Task.FromResult(Result.Exito(1)), CancellationToken.None);

        resultado.Error.Codigo.Should().Be(DocumentoEnHistorial.Codigo);
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public async Task Sin_documento_o_sin_acreditacion_que_mirar_no_se_confirma(bool hayDocumento, bool hayAcreditacion)
    {
        var documento = Documento.DeTrabajador(Guid.NewGuid(), Guid.NewGuid(), new DateOnly(2026, 1, 1), VigenciaDocumento.NoCaduca);
        var acreditacion = new AcreditacionDocumentoPlataforma(documento.Id, Guid.NewGuid());
        var documentos = new DocumentoRepositorioFalso();
        if (hayDocumento) documentos.Documentos.Add(documento);
        var acreditaciones = new AcreditacionDocumentoPlataformaRepositorioFalso();
        if (hayAcreditacion) acreditaciones.Acreditaciones.Add(acreditacion);
        var transaccion = new TransaccionDeComandoFalsa();
        var comprobacion = new HistorialDeAcreditacionBehavior<MarcarAcreditacionSubidaCommand, Result>(new ServiceCollection()
            .AddSingleton<ITransaccionDeComando>(transaccion)
            .AddSingleton<IAcreditacionDocumentoPlataformaRepository>(acreditaciones)
            .AddSingleton<IDocumentoRepository>(documentos)
            .BuildServiceProvider());

        var resultado = await comprobacion.Handle(new MarcarAcreditacionSubidaCommand(acreditacion.Id, acreditacion.Version),
            _ => Task.FromResult(Result.Exito()), CancellationToken.None);

        resultado.Error.Codigo.Should().Be("Acreditacion.NoEncontrada");
        transaccion.Confirmadas.Should().Be(0);
        transaccion.Deshechas.Should().Be(1);
    }

    private static (HistorialDeAcreditacionBehavior<MarcarAcreditacionSubidaCommand, Result>, TransaccionDeComandoFalsa, Documento, AcreditacionDocumentoPlataforma) Montar()
    {
        var documento = Documento.DeTrabajador(Guid.NewGuid(), Guid.NewGuid(), new DateOnly(2026, 1, 1), VigenciaDocumento.NoCaduca);
        var acreditacion = new AcreditacionDocumentoPlataforma(documento.Id, Guid.NewGuid());
        var transaccion = new TransaccionDeComandoFalsa();
        return (Comprobacion<MarcarAcreditacionSubidaCommand, Result>(documento, acreditacion, transaccion), transaccion, documento, acreditacion);
    }

    private static HistorialDeAcreditacionBehavior<TRequest, TResponse> Comprobacion<TRequest, TResponse>(
        Documento documento, AcreditacionDocumentoPlataforma acreditacion, TransaccionDeComandoFalsa transaccion)
        where TRequest : notnull
    {
        var documentos = new DocumentoRepositorioFalso();
        documentos.Documentos.Add(documento);
        var acreditaciones = new AcreditacionDocumentoPlataformaRepositorioFalso();
        acreditaciones.Acreditaciones.Add(acreditacion);
        return new(new ServiceCollection()
            .AddSingleton<ITransaccionDeComando>(transaccion)
            .AddSingleton<IAcreditacionDocumentoPlataformaRepository>(acreditaciones)
            .AddSingleton<IDocumentoRepository>(documentos)
            .BuildServiceProvider());
    }

    private static void Sustituir(Documento documento) => documento.SustituirPor(
        Documento.DeTrabajador(documento.TrabajadorId!.Value, documento.TipoDocumentoId, new DateOnly(2026, 2, 1), VigenciaDocumento.NoCaduca),
        MotivoSustitucionDocumento.Renovacion, DateTime.UtcNow);
}
