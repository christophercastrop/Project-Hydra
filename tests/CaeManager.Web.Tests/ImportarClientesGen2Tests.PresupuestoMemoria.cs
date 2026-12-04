using System.Reflection;
using System.Text;
using Bunit;
using CaeManager.Application.Common;
using CaeManager.Application.Importacion.Queries;
using FluentAssertions;
using Microsoft.Extensions.Options;
using PaginaImportacion = CaeManager.Web.Features.Importacion.Pages.Importacion;

namespace CaeManager.Web.Tests;

/// <summary>
/// T8b H3 (OWASP API4:2023, ASVS 4.0.3 V12.1.1): la página de Importación no carga el archivo subido sin reservar antes su
/// sitio en el presupuesto de memoria del proceso, que comparten todos los Tenants. Sin hueco no se lee ni se analiza nada y
/// se avisa; con hueco, el análisis recibe el archivo con la reserva viva y la reserva se suelta al terminar.
/// </summary>
public partial class ImportarClientesGen2Tests
{
    private readonly PresupuestoMemoriaDocumentos _presupuestoMemoria = new(
        Options.Create(new OpcionesPresupuestoMemoriaDocumentos
        {
            MaximoBytes = OpcionesPresupuestoMemoriaDocumentos.MinimoBytes,
            EsperaMaxima = TimeSpan.FromMilliseconds(50)
        }),
        TimeProvider.System);

    [Fact]
    public async Task Sin_hueco_en_el_presupuesto_de_memoria_no_se_lee_ni_se_analiza_el_archivo_y_se_avisa()
    {
        var analizado = false;
        var escenario = new Escenario
        {
            Interceptar = peticion =>
            {
                analizado |= peticion is AnalizarPlantillaClientesQuery;
                return null;
            }
        };
        var (cut, _) = Renderizar(escenario);
        using var ocupado = await _presupuestoMemoria.ReservarAsync(_presupuestoMemoria.Maximo);

        await Pulsar(cut, "Continuar con Plantilla de Clientes");
        await Subir(cut, "datos.xlsx", "datos");

        cut.Find(".alerta-formulario").TextContent.Should().Contain(PresupuestoMemoriaAgotadoException.MensajeUsuario);
        analizado.Should().BeFalse("sin reserva el archivo no se carga, así que no hay nada que analizar");
        _presupuestoMemoria.Reservado.Should().Be(ocupado.Bytes, "el intento rechazado no deja nada reservado");
    }

    [Fact]
    public async Task Con_hueco_el_analisis_recibe_el_archivo_con_su_reserva_viva_y_al_terminar_la_suelta()
    {
        long? reservadoDuranteElAnalisis = null;
        byte[]? recibido = null;
        var escenario = new Escenario
        {
            Interceptar = peticion =>
            {
                if (peticion is AnalizarPlantillaClientesQuery consulta)
                {
                    reservadoDuranteElAnalisis = _presupuestoMemoria.Reservado;
                    recibido = consulta.ContenidoArchivo;
                }

                return null;
            }
        };
        escenario.Plan<AnalizarPlantillaClientesQuery>("existentes", [Fila("Refrielectric S.L.", true, true)]);
        var (cut, _) = Renderizar(escenario);

        await Pulsar(cut, "Continuar con Plantilla de Clientes");
        await Subir(cut, "existentes.xlsx", "existentes");

        var bytes = Encoding.UTF8.GetBytes("existentes");
        recibido.Should().Equal(bytes, "la importación analiza exactamente lo que se subió, como antes");
        reservadoDuranteElAnalisis.Should().Be(bytes.Length, "mientras se analiza, el contenido ocupa su reserva");
        _presupuestoMemoria.Reservado.Should().Be(0, "terminado el análisis el contenido ya no se retiene");
        cut.FindAll(".alerta-formulario").Should().BeEmpty();

        await Pulsar(cut, "Ver plan de importación");
        cut.FindAll(".badges-resumen-plan .badge").Select(Texto).Should().Equal(["0 se crearán", "0 con aviso", "0 se omitirán"]);
    }

    [Fact]
    public void Ninguna_plantilla_admite_mas_que_lo_que_ArchivoSubidoReservado_lee()
    {
        var campo = typeof(PaginaImportacion).GetField("Plantillas", BindingFlags.Static | BindingFlags.NonPublic)!;
        var plantillas = ((System.Collections.IEnumerable)campo.GetValue(null)!).Cast<object>().ToList();

        plantillas.Should().HaveCount(4, "control positivo: el campo que se inspecciona es la lista de plantillas");
        foreach (var plantilla in plantillas)
        {
            var tope = (long)plantilla.GetType().GetProperty("TamanoMaximoBytes")!.GetValue(plantilla)!;
            tope.Should().BeLessThanOrEqualTo(LimitesArchivoSubido.TamanoMaximoBytes,
                "un tope mayor anunciaría un tamaño que la lectura con reserva rechazaría");
        }
    }
}
