using CaeManager.Application.Common;
using FluentAssertions;
using Microsoft.Extensions.Options;

namespace CaeManager.Web.Tests;

/// <summary>
/// Invariante de las páginas Blazor que RETIENEN un archivo subido con su reserva en el presupuesto de memoria compartido
/// (<c>ArchivoSubidoReservado</c> o una <c>ReservaMemoriaDocumentos</c> equivalente): en cada salida del archivo —sustituirlo,
/// cerrar el modal o el cajón, descartarlo, desmontar la página, publicar o guardar— la reserva del archivo queda devuelta, y
/// en el momento de llamar al Command (cuyo almacenamiento reserva por su cuenta el claro y el cifrado) no queda retenida
/// ninguna: si siguiera, el guardado esperaría a la propia página y, con una petición mayor en cola entre las dos, se
/// bloquearían hasta rechazarse (OWASP API4:2023, ASVS 4.0.3 V12.1.1, CWE-400). La excepción es un Command que guarda con
/// <see cref="IFileStorageService.GuardarContenidoReservadoAsync"/> (la publicación de la Información del Centro): ese
/// almacenamiento no copia el archivo ni espera, así que la página lo conserva con su reserva durante la llamada, y se
/// afirma con <see cref="RetenidoEnLaLlamada.DebeSerSoloElArchivo"/>.
///
/// <para>
/// <b>Cómo adoptarlo en una página nueva.</b> Un <c>[Fact]</c> por salida, con el presupuesto REAL de la prueba (no un doble:
/// lo que se observa es <see cref="PresupuestoMemoriaDocumentos.Reservado"/>):
/// <list type="number">
/// <item><see cref="ComprobarSalidaAsync"/> para «retener, salir, comprobar»: exige antes de salir que la página retenga lo
/// esperado (sin esa precondición un test sobre una página que nunca retiene pasaría en vacío) y después de salir lo que
/// queda (por defecto, nada).</item>
/// <item><see cref="RetenidoEnLaLlamada"/> para el momento de llamar al Command o a la Query de guardado: se llama a
/// <see cref="RetenidoEnLaLlamada.Observar"/> desde el doble del mediador y se afirma
/// <see cref="RetenidoEnLaLlamada.DebeSerCero"/> al terminar.</item>
/// </list>
/// Una salida que NO libera se deja como <c>[Fact(Skip = "...")]</c> con el defecto descrito, nunca corregida de pasada.
/// </para>
///
/// <para>
/// <b>Lo que NO observa.</b> La reserva de una lectura cuyo contenido sigue en uso por un análisis en vuelo (la página la
/// devuelve al terminar el análisis, no al salir: se comprueba con el análisis retenido y soltado) ni el consumo real de
/// memoria del proceso: solo la cuenta del presupuesto. La cobertura por página y salida está en el cuerpo de la PR que lo
/// introdujo.
/// </para>
/// </summary>
internal static class InvarianteReservaArchivoRetenido
{
    /// <summary>Presupuesto real con espera corta, como el de las pruebas de las páginas (suelo de producción si no se indica otro).</summary>
    public static PresupuestoMemoriaDocumentos NuevoPresupuesto(long? maximoBytes = null) => new(
        Options.Create(new OpcionesPresupuestoMemoriaDocumentos
        {
            MaximoBytes = maximoBytes ?? OpcionesPresupuestoMemoriaDocumentos.MinimoBytes,
            EsperaMaxima = TimeSpan.FromMilliseconds(50)
        }),
        TimeProvider.System);

    /// <summary>
    /// Retiene, comprueba que la página retiene de verdad <paramref name="retenidoEsperado"/>, ejecuta la salida y comprueba
    /// que queda <paramref name="quedaEsperado"/> (por defecto, nada: la salida devolvió la reserva del archivo).
    /// </summary>
    /// <param name="presupuesto">El mismo presupuesto que usa la página bajo prueba, y nadie más: arranca en cero.</param>
    /// <param name="salida">Nombre de la salida, para el mensaje del fallo.</param>
    /// <param name="retener">Deja el archivo retenido (elegirlo, o iniciar la lectura que lo retendrá).</param>
    /// <param name="retenidoEsperado">Lo que la página retiene antes de salir: tiene que ser positivo.</param>
    /// <param name="salir">La salida bajo prueba. Puede terminar de forma asíncrona.</param>
    /// <param name="quedaEsperado">
    /// Lo que debe quedar tras salir. Cero salvo cuando la salida SUSTITUYE el archivo (queda el nuevo) o cuando otra
    /// operación ajena, a propósito, ocupa presupuesto (queda solo lo ajeno).
    /// </param>
    public static async Task ComprobarSalidaAsync(
        PresupuestoMemoriaDocumentos presupuesto,
        string salida,
        Func<Task> retener,
        long retenidoEsperado,
        Func<Task> salir,
        long quedaEsperado = 0)
    {
        ArgumentNullException.ThrowIfNull(presupuesto);
        ArgumentNullException.ThrowIfNull(retener);
        ArgumentNullException.ThrowIfNull(salir);

        retenidoEsperado.Should().BePositive("sin un archivo retenido el test no puede ver una fuga");
        presupuesto.Reservado.Should().Be(0, "el test parte sin nada reservado: lo que quede después será de la página bajo prueba");

        await retener();
        presupuesto.Reservado.Should().Be(
            retenidoEsperado,
            $"antes de la salida «{salida}» la página tiene que retener el archivo: si no, esta comprobación pasaría en vacío");

        await salir();
        presupuesto.Reservado.Should().Be(
            quedaEsperado,
            $"la salida «{salida}» tiene que devolver la reserva del archivo retenido y no dejar nada propio");
    }

    /// <summary>
    /// Lo que estaba reservado en el momento de cada llamada al Command (o a la Query) que guarda o publica. Se alimenta
    /// desde el doble del mediador, que es donde la página ya ha hecho todo lo que iba a hacer antes de llamar.
    /// </summary>
    internal sealed class RetenidoEnLaLlamada(PresupuestoMemoriaDocumentos presupuesto)
    {
        public List<long> Observados { get; } = [];

        /// <summary>Anota lo reservado ahora mismo; se llama desde el doble del mediador al recibir la petición.</summary>
        public void Observar() => Observados.Add(presupuesto.Reservado);

        /// <summary>Afirma que hubo al menos una llamada y que en todas la reserva del archivo ya estaba devuelta.</summary>
        public void DebeSerCero(string llamada)
        {
            Observados.Should().NotBeEmpty($"la página tenía que llamar a «{llamada}»: sin llamada no hay nada que observar");
            Observados.Should().OnlyContain(
                reservado => reservado == 0,
                $"al llamar a «{llamada}» el almacenamiento reserva por su cuenta: la reserva del archivo retenido no puede seguir viva");
        }

        /// <summary>
        /// Para un Command que guarda con <see cref="IFileStorageService.GuardarContenidoReservadoAsync"/>: hubo al menos una
        /// llamada y en todas seguía viva la reserva del archivo, y solo ella (<paramref name="bytesArchivo"/>).
        /// </summary>
        public void DebeSerSoloElArchivo(string llamada, long bytesArchivo)
        {
            Observados.Should().NotBeEmpty($"la página tenía que llamar a «{llamada}»: sin llamada no hay nada que observar");
            Observados.Should().OnlyContain(
                reservado => reservado == bytesArchivo,
                $"«{llamada}» guarda sin copiar el archivo retenido: su reserva sigue cubriéndolo, y no queda ninguna otra");
        }
    }
}
