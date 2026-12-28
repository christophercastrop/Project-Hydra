using CaeManager.Application.Common;
using CaeManager.Infrastructure.HerramientasPdf;
using CaeManager.Web.Documentos;
using Microsoft.Extensions.Logging.Abstractions;

namespace CaeManager.IntegrationTests.DocumentosIa;

/// <summary>El proceso aparte de verdad, para las pruebas que abren un PDF como lo abre la aplicación.</summary>
internal static class LectorPdfDePruebas
{
    // Aquí el ensamblado de entrada es el de pruebas. El modo de proceso aparte vive en la web.
    public static LectorPdfEnProcesoAparte Crear() => new(
        new OpcionesProcesoHerramientasPdf { RutaEnsamblado = typeof(ConversorArchivosPdf).Assembly.Location },
        new LanzadorProcesoAislado(NullLogger<LanzadorProcesoAislado>.Instance), NullLogger<LectorPdfEnProcesoAparte>.Instance, new AlertaMuda());

    private sealed class AlertaMuda : IAlertaOperativa
    {
        public void Emitir(string mensaje, NivelAlertaOperativa nivel)
        {
        }

        public void CapturarExcepcion(Exception excepcion)
        {
        }

        public void DejarMigaDePan(string mensaje)
        {
        }

        public IDisposable IniciarAmbitoDeCaptura() => new MemoryStream();
    }
}
