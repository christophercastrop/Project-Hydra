using CaeManager.Application.Comunicaciones.Commands.AprobarRecordatorioConversacion;
using CaeManager.Domain.Common;

namespace CaeManager.Application.Comunicaciones;

/// <summary>
/// ¿El envío no salió porque el hilo que tenía delante quien lo pidió ya no es el guardado? Entonces la pantalla vuelve a leer
/// el hilo antes de dejar enviar otra vez: el aviso pide revisarlo, y con el hilo antiguo pintado un segundo clic mandaría el
/// mensaje sin que nadie hubiera visto lo que cambió.
///
/// <para>Se compara por código, no por texto: el texto es de pantalla y puede cambiar.</para>
/// </summary>
public static class HiloDesfasadoAlEnviar
{
    public static bool EsMotivoDe(Error error) =>
        error.Codigo == PuertaEnvioConversacion.CambioAntesDeEnviar.Codigo
        || error.Codigo == PuertaEnvioConversacion.VinculadaAOtra.Codigo
        || error.Codigo == AprobarRecordatorioConversacionCommandHandler.ErrorYaNoAplica.Codigo;
}
