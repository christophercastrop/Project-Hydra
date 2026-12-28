using CaeManager.Application.Common;
using CaeManager.Application.HerramientasPdf;
using CaeManager.Application.Tests.Documentos;
using CaeManager.Application.Tests.Integraciones;
using CaeManager.Application.Trabajadores.Extraccion;
using CaeManager.Domain.Common;
using FluentAssertions;
using MediatR;
using Xunit;

namespace CaeManager.Application.Tests.HerramientasPdf;

/// <summary>Sin sugerencias se puede dividir a mano: no poder leer el texto no impide abrir la pantalla.</summary>
public class PrepararDivisionPdfQueryHandlerTests
{
    private readonly Guid _empresaId = Guid.NewGuid();

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Sin_poder_leer_el_texto_se_divide_a_mano(bool sinTurno)
    {
        var palabras = new Palabras(sinTurno
            ? () => throw new PresupuestoMemoriaAgotadoException()
            : () => Result.Fallo<IReadOnlyList<PaginaPdf>>(ErroresLecturaPdf.DelLimite()));

        var preparacion = (await PrepararAsync(palabras)).Valor;

        preparacion.NumeroPaginas.Should().Be(4);
        preparacion.TextoLegible.Should().BeFalse();
    }

    /// <summary>Si no consta que terminara quien recibió el PDF, la pantalla tiene que enterarse para no devolver su memoria.</summary>
    [Fact]
    public async Task Un_proceso_que_no_consta_terminado_llega_a_la_pantalla()
    {
        await FluentActions.Awaiting(() => PrepararAsync(new Palabras(() => throw new EntradaPdfRetenidaException())))
            .Should().ThrowAsync<EntradaPdfRetenidaException>();
    }

    private Task<Result<PreparacionDivisionPdf>> PrepararAsync(IExtractorPalabrasPdf palabras) =>
        new PrepararDivisionPdfQueryHandler(new Disponible(), new Divisor(), palabras, new Catalogo(_empresaId))
            .Handle(new PrepararDivisionPdfQuery([1, 2, 3], _empresaId), CancellationToken.None);

    private sealed class Palabras(Func<Result<IReadOnlyList<PaginaPdf>>> leer) : IExtractorPalabrasPdf
    {
        public async Task<Result<IReadOnlyList<PaginaPdf>>> ExtraerPalabrasAsync(
            byte[] contenidoPdf, long tamanoMaximoBytes, CancellationToken cancellationToken)
        {
            await Task.Yield();
            return leer();
        }
    }

    private sealed class Disponible : IDisponibilidadHerramientasPdf
    {
        public ValueTask<bool> EstaDisponibleAsync(CancellationToken cancellationToken = default) => ValueTask.FromResult(true);
    }

    private sealed class Divisor : IDivisorPdf, IPdfParaDividir
    {
        public int NumeroPaginas => 4;
        public bool EstaFirmado => false;

        public Task<Result<IPdfParaDividir>> AbrirAsync(byte[] contenidoPdf, CancellationToken cancellationToken) =>
            Task.FromResult(Result.Exito<IPdfParaDividir>(this));

        public Task<Result<byte[]>> ExtraerPaginasAsync(int paginaInicial, int paginaFinal, long tamanoMaximoBytes, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public void Dispose()
        {
        }
    }

    private sealed class Catalogo(Guid empresaId) : IMediator
    {
        public Task<TResponse> Send<TResponse>(IRequest<TResponse> request, CancellationToken cancellationToken = default) =>
            Task.FromResult((TResponse)(object)Result.Exito(new CatalogoDivisionPdf(
                new EmpresaDivisionPdf(empresaId, "Montajes Norte S.L.", "B12345678"), [], [], [], [])));

        public Task Send<TRequest>(TRequest request, CancellationToken cancellationToken = default) where TRequest : IRequest => throw new NotSupportedException();
        public Task<object?> Send(object request, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public IAsyncEnumerable<TResponse> CreateStream<TResponse>(IStreamRequest<TResponse> request, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public IAsyncEnumerable<object?> CreateStream(object request, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task Publish(object notification, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task Publish<TNotification>(TNotification notification, CancellationToken cancellationToken = default) where TNotification : INotification => throw new NotSupportedException();
    }
}
