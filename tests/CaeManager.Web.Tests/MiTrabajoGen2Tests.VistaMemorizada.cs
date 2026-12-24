using System.Globalization;
using CaeManager.Web.Features.Bandeja;
using FluentAssertions;

namespace CaeManager.Web.Tests;

/// <summary>
/// La vista guarda su última respuesta para no recalcularla en cada lectura del pintado. Una instancia reutilizada, con los
/// mismos conjuntos de desplegados que la página modifica en sitio, tiene que contestar siempre lo que una recién creada.
/// </summary>
public partial class MiTrabajoGen2Tests
{
    [Fact]
    public void La_vista_reutilizada_responde_lo_mismo_que_una_nueva_tras_cada_cambio_del_filtro()
    {
        var datos = Cartera();
        var reutilizada = new MiTrabajoVista(datos);
        var abiertos = new HashSet<string>();
        var tenants = new HashSet<Guid>();
        var severidades = new HashSet<SeveridadMiTrabajo>();
        var filtro = new FiltroMiTrabajo(Abiertos: abiertos, TenantsAbiertos: tenants, SeveridadesAbiertas: severidades);

        void Comprobar(string paso)
        {
            // Dos veces: la primera calcula, la segunda sale de lo guardado.
            for (var i = 0; i < 2; i++)
            {
                var nueva = new MiTrabajoVista(datos);
                reutilizada.Grupos(filtro).Should().BeEquivalentTo(nueva.Grupos(filtro), o => o.WithStrictOrdering(), paso);
                reutilizada.Visibles(filtro).Should().Equal(nueva.Visibles(filtro), paso);
                reutilizada.Alcance(filtro).Should().Equal(nueva.Alcance(filtro), paso);
                reutilizada.Titular(filtro).Should().Be(nueva.Titular(filtro), paso);
                reutilizada.Subtitular(filtro).Should().Be(nueva.Subtitular(filtro), paso);
                reutilizada.ContarTipo(filtro, null).Should().Be(nueva.ContarTipo(filtro, null), paso);
                foreach (var tipo in Enum.GetValues<TipoTareaMiTrabajo>())
                    reutilizada.ContarTipo(filtro, tipo).Should().Be(nueva.ContarTipo(filtro, tipo), $"{paso}, chip {tipo}");
            }
        }

        Comprobar("todo plegado");
        reutilizada.Visibles(filtro).Should().BeEmpty();
        tenants.Add(TenantRefri);
        Comprobar("un Tenant desplegado en el mismo conjunto");
        reutilizada.Visibles(filtro).Should().HaveCount(3);
        abiertos.Add(TenantRefri.ToString());
        Comprobar("su calendario desplegado");
        reutilizada.Visibles(filtro).Should().HaveCount(5);
        tenants.Remove(TenantRefri);
        tenants.Add(TenantDexter);
        Comprobar("otro Tenant, con el mismo número de desplegados");
        filtro = filtro with { Busqueda = "krusty" };
        Comprobar("búsqueda");
        reutilizada.Visibles(filtro).Should().HaveCount(3);
        filtro = filtro with { Busqueda = string.Empty, Tipo = TipoTareaMiTrabajo.Vencidos };
        Comprobar("chip de tipo");
        filtro = filtro with { Tipo = null, TenantId = TenantDexter };
        Comprobar("una Empresa");
        filtro = filtro with { TenantId = null, Agrupar = AgruparMiTrabajo.Severidad };
        severidades.Add(SeveridadMiTrabajo.Bloqueo);
        Comprobar("por severidad");
        filtro = filtro with { Agrupar = AgruparMiTrabajo.Tenant, Orden = OrdenMiTrabajo.Cliente };
        Comprobar("por Cliente");
    }

    [Fact]
    public void La_vista_no_sirve_los_rotulos_de_otra_cultura()
    {
        var datos = Cartera();
        var reutilizada = new MiTrabajoVista(datos);
        var filtro = new FiltroMiTrabajo(Agrupar: AgruparMiTrabajo.Severidad);
        foreach (var cultura in new[] { "es", "en" })
            EnCultura(cultura, () => reutilizada.Grupos(filtro).Select(g => g.Etiqueta)
                .Should().Equal(new MiTrabajoVista(datos).Grupos(filtro).Select(g => g.Etiqueta), CultureInfo.CurrentUICulture.Name));
    }
}