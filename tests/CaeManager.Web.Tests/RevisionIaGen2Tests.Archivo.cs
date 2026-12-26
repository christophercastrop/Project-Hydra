using Bunit;
using CaeManager.Application.Documentos.Queries.ObtenerRevisionesIaPendientes;
using CaeManager.Infrastructure.Identity;
using CaeManager.Web.Features.Documentos.Components;
using FluentAssertions;
using Microsoft.AspNetCore.Components.Web;

namespace CaeManager.Web.Tests;

/// <summary>
/// Sin archivo visible no hay «Aceptar» (decisión de Chris, 2026-12-06): si el visor no puede abrir el archivo de la
/// revisión seleccionada, el lateral deja solo «Corregir a mano…» y «Descartar la lectura» y dice por qué. Mientras no se
/// sabe, o si la comprobación falla, tampoco hay «Aceptar». El servidor lo impone por su cuenta (AlertasEnRevisionIaTests).
/// </summary>
public partial class RevisionIaGen2Tests
{
    private const string TextoAceptar = "Aceptar detección";

    private static List<string> TextosDeBotones(IRenderedComponent<RevisionIaTab> cut) =>
        cut.FindAll("button").Select(b => b.TextContent.Trim()).ToList();

    [Fact]
    public void Sin_archivo_no_se_pinta_aceptar_y_quedan_corregir_y_descartar_con_el_motivo()
    {
        var cut = Renderizar(new MediadorFalso { Revisiones = [Revision("Sin archivo", 97, Vence)], AlComprobarArchivo = _ => false });

        cut.WaitForAssertion(() => cut.FindAll("[data-testid=revision-ia-sin-archivo]").Should().ContainSingle());
        TextosDeBotones(cut).Should().NotContain(TextoAceptar);
        Boton(cut, "Corregir a mano…");
        Boton(cut, "Descartar la lectura");
        cut.Find("[data-testid=revision-ia-sin-archivo]").TextContent.Should().Contain("No se puede abrir el archivo");
        cut.FindAll("#consecuencia-aceptar-deteccion").Should().BeEmpty("sin «Aceptar» no se explica qué pasa al aceptar");
    }

    [Fact]
    public void Con_archivo_se_pintan_las_tres_acciones_sin_el_aviso()
    {
        var mediador = new MediadorFalso { Revisiones = [Revision("Con archivo", 97, Vence)] };
        var cut = Renderizar(mediador);

        cut.WaitForAssertion(() => Boton(cut, TextoAceptar));
        Boton(cut, "Corregir a mano…");
        Boton(cut, "Descartar la lectura");
        cut.FindAll("[data-testid=revision-ia-sin-archivo]").Should().BeEmpty();
        cut.FindAll("#consecuencia-aceptar-deteccion").Should().ContainSingle();
        mediador.Enviadas.OfType<ComprobarArchivoRevisionIaQuery>()
            .Should().ContainSingle("se pregunta una vez por la revisión seleccionada");
    }

    [Fact]
    public async Task Mientras_se_comprueba_el_archivo_no_hay_aceptar_y_aparece_al_confirmarse()
    {
        var espera = new TaskCompletionSource();
        var mediador = new MediadorFalso
        {
            Revisiones = [Revision("En comprobación", 97, Vence)],
            Retener = r => r is ComprobarArchivoRevisionIaQuery
                ? espera.Task.WaitAsync(TimeSpan.FromSeconds(10))
                : null
        };
        var cut = Renderizar(mediador);

        cut.WaitForAssertion(() => Boton(cut, "Corregir a mano…"));
        TextosDeBotones(cut).Should().NotContain(TextoAceptar, "aún no se sabe si el visor puede abrir el archivo");
        cut.FindAll("[data-testid=revision-ia-sin-archivo]").Should().BeEmpty();

        await cut.InvokeAsync(espera.SetResult);

        cut.WaitForAssertion(() => Boton(cut, TextoAceptar));
    }

    [Fact]
    public void Si_la_comprobacion_falla_no_hay_aceptar()
    {
        var cut = Renderizar(new MediadorFalso
        {
            Revisiones = [Revision("Falla", 97, Vence)],
            AlComprobarArchivo = _ => throw new InvalidOperationException("almacén caído")
        });

        cut.WaitForAssertion(() => cut.FindAll("[data-testid=revision-ia-sin-archivo]").Should().ContainSingle());
        cut.Find("[data-testid=revision-ia-sin-archivo]").TextContent.Should().Contain("No hemos podido comprobar",
            "un fallo de la comprobación no se presenta como archivo ausente");
        TextosDeBotones(cut).Should().NotContain(TextoAceptar);
        Boton(cut, "Corregir a mano…");
    }

    [Fact]
    public async Task Cada_carga_de_la_cola_vuelve_a_preguntar_por_el_archivo()
    {
        var revision = Revision("Recargada", 97, Vence);
        var disponible = true;
        var mediador = new MediadorFalso { Revisiones = [revision], AlComprobarArchivo = _ => disponible };
        var cut = Renderizar(mediador);
        cut.WaitForAssertion(() => Boton(cut, TextoAceptar));

        disponible = false;
        await InvocarPrivadoAsync(cut, "CargarAsync", true, null);

        cut.WaitForAssertion(() => cut.FindAll("[data-testid=revision-ia-sin-archivo]").Should().ContainSingle());
        TextosDeBotones(cut).Should().NotContain(TextoAceptar, "el archivo se fue del almacén entre una carga y otra");
        mediador.Enviadas.OfType<ComprobarArchivoRevisionIaQuery>().Should().HaveCount(2);
    }

    [Fact]
    public async Task Una_recarga_descarta_la_respuesta_anterior_sobre_el_archivo()
    {
        var revision = Revision("Recargada durante la comprobación", 97, Vence);
        var inicio = new TaskCompletionSource();
        var espera = new TaskCompletionSource();
        ComprobarArchivoRevisionIaQuery? primeraConsulta = null;
        var mediador = new MediadorFalso
        {
            Revisiones = [revision],
            Retener = peticion =>
            {
                if (peticion is not ComprobarArchivoRevisionIaQuery consulta || primeraConsulta is not null)
                    return null;

                primeraConsulta = consulta;
                return EsperarComandoAsync(inicio, espera);
            },
            AlComprobarArchivo = consulta => ReferenceEquals(consulta, primeraConsulta)
        };
        var cut = Renderizar(mediador);
        await inicio.Task.WaitAsync(TimeSpan.FromSeconds(10));

        await InvocarPrivadoAsync(cut, "CargarAsync", true, null);
        mediador.Enviadas.OfType<ObtenerRevisionesIaPendientesQuery>().Should().HaveCount(2);
        mediador.Enviadas.OfType<ComprobarArchivoRevisionIaQuery>().Should().ContainSingle(
            "la comprobación de la misma revisión sigue en vuelo durante la recarga");

        await cut.InvokeAsync(espera.SetResult);

        cut.WaitForState(() => cut.FindAll("[data-testid=revision-ia-sin-archivo]").Count > 0
            || TextosDeBotones(cut).Contains(TextoAceptar));
        TextosDeBotones(cut).Should().NotContain(TextoAceptar);
        cut.FindAll("[data-testid=revision-ia-sin-archivo]").Should().ContainSingle();
        mediador.Enviadas.OfType<ComprobarArchivoRevisionIaQuery>()
            .Select(consulta => consulta.RevisionId).Should().Equal(revision.Id, revision.Id);
    }

    [Fact]
    public async Task Cada_revision_se_comprueba_con_su_archivo_al_cambiar_de_seleccion()
    {
        var conArchivo = Revision("Con archivo", 60, Vence);
        var sinArchivo = Revision("Sin archivo", 70, Vence);
        var cut = Renderizar(new MediadorFalso
        {
            Revisiones = [conArchivo, sinArchivo],
            AlComprobarArchivo = c => c.RevisionId == conArchivo.Id
        });
        cut.WaitForAssertion(() => Boton(cut, TextoAceptar));

        await Navegar(cut, "Siguiente (J)").ClickAsync(new MouseEventArgs());

        cut.WaitForAssertion(() => cut.FindAll("[data-testid=revision-ia-sin-archivo]").Should().ContainSingle());
        TextosDeBotones(cut).Should().NotContain(TextoAceptar);

        await Navegar(cut, "Anterior (K)").ClickAsync(new MouseEventArgs());

        cut.WaitForAssertion(() => Boton(cut, TextoAceptar));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Consulta_no_tiene_acciones_de_escritura_haya_o_no_archivo(bool archivoDisponible)
    {
        Registrar(new MediadorFalso { Revisiones = [Revision("Primera", 97, Vence)], AlComprobarArchivo = _ => archivoDisponible });
        this.ConRolDeEscritura(Roles.Consulta);

        var cut = Render<RevisionIaTab>();

        cut.WaitForAssertion(() => cut.FindAll(archivoDisponible ? "#consecuencia-aceptar-deteccion" : "[data-testid=revision-ia-sin-archivo]")
            .Should().ContainSingle("control positivo: la comprobación terminó"));
        TextosDeBotones(cut).Should().NotContain(TextoAceptar).And.NotContain("Corregir a mano…").And.NotContain("Descartar la lectura");
    }
}
