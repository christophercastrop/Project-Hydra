using CaeManager.Application.Auditoria.Queries;
using CaeManager.Application.Common;
using CaeManager.Application.Usuarios.Queries.ObtenerNombreCuenta;
using CaeManager.Web.Features.Auditoria;
using ClosedXML.Excel;
using FluentAssertions;
using MediatR;
using Microsoft.AspNetCore.Http.HttpResults;

namespace CaeManager.Web.Tests;

/// <summary>
/// La exportación de Auditoría es la copia que sale de la aplicación: con una impersonación no atribuye la acción solo al
/// Usuario simulado. «Usuario» lleva al simulado y «Actor real» a quien estaba detrás del teclado; sin impersonación, la
/// segunda celda queda vacía.
/// </summary>
public class AuditoriaExportacionActorRealTests
{
    private static readonly Guid Simulado = Guid.NewGuid();
    private static readonly Guid Real = Guid.NewGuid();
    private static readonly Guid Ajeno = Guid.NewGuid();

    [Fact]
    public async Task Con_un_Usuario_simulado_el_Excel_nombra_al_Actor_real_en_su_propia_columna()
    {
        var hoja = await ExportarAsync(
            Fila("RegistroAcceso", "EntradaRegistrada", Simulado, Real),
            Fila("Trabajador", "Creado", Real, Real),
            Fila("Empresa", "Creado", Real, null));

        hoja.Cell(1, 5).GetString().Should().Be("Actor real");
        (hoja.Cell(2, 4).GetString(), hoja.Cell(2, 5).GetString()).Should().Be(("Marta Ruiz", "Pablo Soto"));
        (hoja.Cell(3, 4).GetString(), hoja.Cell(3, 5).GetString()).Should().Be(("Pablo Soto", string.Empty), "sin impersonación no se repite");
        (hoja.Cell(4, 4).GetString(), hoja.Cell(4, 5).GetString()).Should().Be(("Pablo Soto", string.Empty), "fila anterior a la columna");
    }

    [Fact]
    public async Task Un_Actor_real_que_Identity_no_resuelve_sale_sin_nombre_y_sin_decir_que_esta_eliminado()
    {
        var hoja = await ExportarAsync(Fila("CredencialAcceso", "CredencialRevocada", Simulado, Ajeno));

        hoja.Cell(2, 5).GetString().Should().Be("Nombre no disponible");
    }

    private static RegistroAuditoriaListaDto Fila(string entidad, string accion, Guid? usuario, Guid? actorReal) =>
        new(Guid.NewGuid(), entidad, Guid.NewGuid(), accion, usuario, DateTime.UtcNow, false, false, null, actorReal);

    private static async Task<IXLWorksheet> ExportarAsync(params RegistroAuditoriaListaDto[] filas)
    {
        var resultado = await AuditoriaEndpoints.ExportarAsync(null, null, null, new Mediador(filas), new RegistroExportacionFalso(), default);

        var flujo = new MemoryStream();
        await resultado.Should().BeOfType<FileStreamHttpResult>().Subject.FileStream.CopyToAsync(flujo);
        flujo.Position = 0;
        return new XLWorkbook(flujo).Worksheet(1);
    }

    private sealed class RegistroExportacionFalso : IRegistroExportacionService
    {
        public Task RegistrarAsync(string entidadTipo, int filas, IReadOnlyDictionary<string, string> criterios,
            CancellationToken cancellationToken = default) => Task.CompletedTask;
    }

    private sealed class Mediador(RegistroAuditoriaListaDto[] filas) : IMediator
    {
        public Task<TResponse> Send<TResponse>(IRequest<TResponse> request, CancellationToken cancellationToken = default)
        {
            object respuesta = request switch
            {
                ObtenerAuditoriaQuery consulta => new ResultadoPaginado<RegistroAuditoriaListaDto>(
                    consulta.Pagina == 1 ? filas : [], filas.Length, consulta.Pagina, consulta.TamanoPagina),
                ObtenerNombreCuentaQuery { UsuarioId: var id } => NombreDe(id)!,
                _ => throw new NotSupportedException(request.GetType().Name),
            };
            return Task.FromResult((TResponse)respuesta);
        }

        private static NombreCuentaDto? NombreDe(Guid id) =>
            id == Simulado ? new NombreCuentaDto("Marta Ruiz", "marta@example.test")
            : id == Real ? new NombreCuentaDto("Pablo Soto", "pablo@example.test")
            : null;

        public Task<object?> Send(object request, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task Send<TRequest>(TRequest request, CancellationToken cancellationToken = default) where TRequest : IRequest => throw new NotSupportedException();
        public IAsyncEnumerable<TResponse> CreateStream<TResponse>(IStreamRequest<TResponse> request, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public IAsyncEnumerable<object?> CreateStream(object request, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task Publish(object notification, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task Publish<TNotification>(TNotification notification, CancellationToken cancellationToken = default)
            where TNotification : INotification => Task.CompletedTask;
    }
}
