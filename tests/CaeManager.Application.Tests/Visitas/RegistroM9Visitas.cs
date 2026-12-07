using CaeManager.Application.Visitas.Antelacion;
using FluentAssertions;
using Microsoft.Extensions.Logging;

namespace CaeManager.Application.Tests.Visitas;

internal static class RegistroM9Visitas
{
    public const string Correo = "persona@ejemplo.test";

    public static void Comprobar<T>(RegistroQueCapturaTodo<T> registro, string plantilla, string campoId, Guid id, string tipoExcepcion)
    {
        registro.DebeEstarLimpioDeDatosPersonales(Correo);
        var texto = plantilla.Replace($"{{{campoId}}}", id.ToString(), StringComparison.Ordinal);
        var entrada = registro.Entradas.Should().ContainSingle(e => e.Contenido.StartsWith(texto, StringComparison.Ordinal)).Subject;
        entrada.Nivel.Should().Be(LogLevel.Warning);
        entrada.Contenido.Should().Contain($"{campoId}={id}").And.Contain($"Diagnostico={tipoExcepcion}");
    }

    public sealed class EvaluadorQueFalla : IEvaluadorExpedienteVisitaService
    {
        public Task<bool> EvaluarAsync(Guid visitaId, CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException(Correo);

        public Task EvaluarPorDocumentoAsync(Guid documentoId, CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException(Correo);
    }
}
