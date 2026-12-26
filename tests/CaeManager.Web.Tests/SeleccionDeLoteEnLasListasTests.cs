using System.Reflection;
using Bunit;
using CaeManager.Web.Components.DesignSystem;
using FluentAssertions;
using MediatR;
using Microsoft.AspNetCore.Components;
namespace CaeManager.Web.Tests;

// El lote solo actúa sobre la lista vigente, comprobado en las ocho listas que no son Vehículos (la suya está en
// VehiculosEstadoDocumentalTests.LoteTrasFallo): con la lectura en vuelo y al responder, bien o mal. Usa reflexión
// para marcar y abrir la confirmación igual en las ocho, porque cada una tiene su propio doble y su propio marcado.

internal sealed class MediadorQueRetiene(IMediator dentro, string consulta) : IMediator
{
    public TaskCompletionSource? Puerta;
    public int Retenidas;
    public async Task<T> Send<T>(IRequest<T> r, CancellationToken ct = default)
    { if (Puerta is { } p && r.GetType().Name == consulta) { Retenidas++; await p.Task; } return await dentro.Send(r, ct); }
    public Task Send<T>(T r, CancellationToken ct = default) where T : IRequest => dentro.Send(r, ct);
    public Task<object?> Send(object r, CancellationToken ct = default) => dentro.Send(r, ct);
    public IAsyncEnumerable<T> CreateStream<T>(IStreamRequest<T> r, CancellationToken ct = default) => dentro.CreateStream(r, ct);
    public IAsyncEnumerable<object?> CreateStream(object r, CancellationToken ct = default) => dentro.CreateStream(r, ct);
    public Task Publish(object n, CancellationToken ct = default) => dentro.Publish(n, ct);
    public Task Publish<T>(T n, CancellationToken ct = default) where T : INotification => dentro.Publish(n, ct);
}
internal static class LoteSobreLaListaVigente
{
    const BindingFlags F = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;
    public static async Task Comprobar<T>(IRenderedComponent<T> cut, string consulta, string dialogo, bool falla, Func<int> comandos) where T : class, IComponent
    {
        var pg = cut.Instance; var t = typeof(T);
        object Campo(string n) => t.GetField(n, F)!.GetValue(pg)!;
        HashSet<Guid> Sel() => (HashSet<Guid>)Campo("_seleccionados");
        List<Guid> Filas() => ((System.Collections.IEnumerable)Campo("_elementosPagina")).Cast<object>().Select(o => (Guid)o.GetType().GetProperty("Id")!.GetValue(o)!).ToList();
        cut.WaitForAssertion(() => Filas().Should().NotBeEmpty());
        var prop = t.GetProperty("Mediator", F)!;
        var ret = new MediadorQueRetiene((IMediator)prop.GetValue(pg)!, consulta); prop.SetValue(pg, ret);
        var id = Filas()[0];
        Task Marcar() => cut.InvokeAsync(() => { t.GetMethod("AlternarSeleccion", F)!.Invoke(pg, [id, true]); t.GetField(dialogo, F)!.SetValue(pg, true); });
        Task Tecla(string k) => cut.InvokeAsync(() => (Task)t.GetMethod("ManejarAtajoAsync", F)!.Invoke(pg, [k])!);
        await Marcar(); Sel().Should().HaveCount(1);
        ret.Puerta = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var b = cut.InvokeAsync(() => cut.FindComponent<BarraFiltros>().Instance.BusquedaChanged.InvokeAsync("a"));
        cut.WaitForAssertion(() => ret.Retenidas.Should().BeGreaterThan(0));
        cut.WaitForAssertion(() => Sel().Should().BeEmpty("en vuelo"));
        ((bool)Campo(dialogo)).Should().BeFalse("en vuelo");
        await Tecla("j"); await Tecla("x"); Sel().Should().BeEmpty("teclado en vuelo");
        await Marcar();
        if (falla) ret.Puerta.SetException(new InvalidOperationException("x")); else ret.Puerta.SetResult();
        await b;
        cut.WaitForAssertion(() => ((bool)Campo("_cargando")).Should().BeFalse());
        cut.WaitForAssertion(() => Sel().Should().BeEmpty("tras responder"));
        ((bool)Campo(dialogo)).Should().BeFalse("tras responder");
        if (falla) { ((bool)Campo("_errorCarga")).Should().BeTrue(); await Tecla("j"); await Tecla("x"); Sel().Should().BeEmpty("teclado tras fallo"); cut.FindAll(".barra-acciones-lote").Should().BeEmpty(); }
        comandos().Should().Be(0);
    }
}
public partial class CentrosListaGen2Tests { [Theory][InlineData(true)][InlineData(false)] public Task Al_pedir_otra_lista_no_queda_lote_sobre_la_anterior_en_Centros(bool f) { var c = Renderizar(Centro("A Centro"), Centro("B Centro")); return LoteSobreLaListaVigente.Comprobar(c, "ObtenerCentrosQuery", "_confirmarEliminarLoteVisible", f, () => 0); } }
public partial class ClientesListaGen2Tests { [Theory][InlineData(true)][InlineData(false)] public Task Al_pedir_otra_lista_no_queda_lote_sobre_la_anterior_en_Clientes(bool f) { var m = new MediatorFalso { Almacen = { Cliente("Aislamientos A"), Cliente("Montajes A") } }; return LoteSobreLaListaVigente.Comprobar(Renderizar(m), "ObtenerClientesQuery", "_confirmarEliminarLoteVisible", f, () => 0); } }
public partial class EmpresasListaGen2Tests { [Theory][InlineData(true)][InlineData(false)] public Task Al_pedir_otra_lista_no_queda_lote_sobre_la_anterior_en_Empresas(bool f) { var m = new MediatorFalso { Almacen = { Empresa("Refrielectric S.A."), Empresa("Montajes Ebro") } }; return LoteSobreLaListaVigente.Comprobar(Renderizar(m), "ObtenerEmpresasQuery", "_confirmarEliminarLoteVisible", f, () => 0); } }
public partial class SubcontratasListaGen2Tests { [Theory][InlineData(true)][InlineData(false)] public Task Al_pedir_otra_lista_no_queda_lote_sobre_la_anterior_en_Subcontratas(bool f) { var m = new MediatorFalso { Subcontratas = [Subcontrata("Andamios"), Subcontrata("Pinturas")] }; return LoteSobreLaListaVigente.Comprobar(Renderizar(m), "ObtenerSubcontratasQuery", "_confirmarEliminarLoteVisible", f, () => 0); } }
public partial class IncidenciasGen2Tests { [Theory][InlineData(true)][InlineData(false)] public Task Al_pedir_otra_lista_no_queda_lote_sobre_la_anterior_en_Incidencias(bool f) => LoteSobreLaListaVigente.Comprobar(Renderizar(new MediadorControlado { Filas = [Fila(IdAlfa, "Centro Alfa"), Fila(IdBeta, "Centro Beta")] }), "ObtenerIncidenciasQuery", "_confirmarEliminarLoteVisible", f, () => 0); }
public partial class DocumentosGen2Tests { [Theory][InlineData(true)][InlineData(false)] public Task Al_pedir_otra_lista_no_queda_lote_sobre_la_anterior_en_Documentos(bool f) { var (c, _) = Renderizar(ConDocumentos(Documento("Reconocimiento"), Documento("Formación PRL"))); return LoteSobreLaListaVigente.Comprobar(c, "ObtenerDocumentosQuery", "_confirmarEliminarLoteVisible", f, () => 0); } }
public partial class TrabajadoresListaGen2Tests { [Theory][InlineData(true, "_confirmarEliminarLoteVisible")][InlineData(false, "_confirmarEliminarLoteVisible")][InlineData(true, "_asignarCentroVisible")][InlineData(false, "_asignarCentroVisible")] public Task Al_pedir_otra_lista_no_queda_lote_sobre_la_anterior_en_Trabajadores(bool f, string d) { var m = new MediatorFalso { Almacen = { Trabajador("Ana", "Moreno"), Trabajador("Carla", "Molina") } }; return LoteSobreLaListaVigente.Comprobar(Renderizar(m), "ObtenerTrabajadoresQuery", d, f, () => 0); } }
public partial class VisitasGen2Tests { [Theory][InlineData(true)][InlineData(false)] public Task Al_pedir_otra_lista_no_queda_lote_sobre_la_anterior_en_Visitas(bool f) { var m = new MediatorVisitas { Visitas = { Visita("Centro Norte"), Visita("Planta Zaragoza") } }; return LoteSobreLaListaVigente.Comprobar(Renderizar(m), "ObtenerVisitasQuery", "_confirmarCancelarLoteVisible", f, () => m.Comandos.Count); } }
