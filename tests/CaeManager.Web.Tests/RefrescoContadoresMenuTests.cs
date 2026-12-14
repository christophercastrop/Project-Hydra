using System.Security.Claims;
using Bunit;
using CaeManager.Application.Common;
using CaeManager.Web.Components.Layout;
using FluentAssertions;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.Extensions.DependencyInjection;

namespace CaeManager.Web.Tests;

public class RefrescoContadoresMenuTests : BunitContext
{
    private sealed class Seleccion : ITenantActual, IAvisoSeleccionRetirada
    {
        public Guid? TenantId { get; private set; } = Guid.NewGuid();
        public event Action<Guid>? TenantSeleccionadoRetirado;

        public void Retirar()
        {
            var anterior = TenantId!.Value;
            TenantId = Guid.NewGuid();
            TenantSeleccionadoRetirado?.Invoke(anterior);
        }
    }

    [Fact]
    public async Task Retirar_la_seleccion_sin_cambiar_el_principal_oculta_el_total_y_descarta_la_lectura_en_vuelo()
    {
        var seleccion = new Seleccion();
        var tenantDelMenu = seleccion.TenantId;
        var respuesta = new TaskCompletionSource<int?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var contador = new ContadorMenuDePrueba(n => n == 1 ? Task.FromResult<int?>(3) : respuesta.Task);
        Services.AddLocalization();
        Services.AddSingleton<ITenantActual>(seleccion);
        Services.AddSingleton<IContadorAsignacionesPendientesMenu>(contador);
        Services.AddScoped<RefrescoContadoresMenu>();
        var menu = Render<ContadorAsignacionesPendientes>(p => p.Add(c => c.TenantDelMenu, tenantDelMenu));
        menu.Find(".nav-asignaciones-pendientes").TextContent.Should().Be("3");
        var refresco = Services.GetRequiredService<RefrescoContadoresMenu>();
        await menu.InvokeAsync(refresco.Solicitar);
        contador.Lecturas.Should().Be(2);
        await Task.Run(seleccion.Retirar);
        menu.WaitForAssertion(() => menu.FindAll(".nav-asignaciones-pendientes").Should().BeEmpty());

        var terminada = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        void Observar(int? _) => terminada.SetResult();
        refresco.Actualizado += Observar;
        respuesta.SetResult(8);
        await terminada.Task.WaitAsync(TimeSpan.FromSeconds(5));
        refresco.Actualizado -= Observar;
        await menu.InvokeAsync(refresco.Solicitar);
        menu.FindAll(".nav-asignaciones-pendientes").Should().BeEmpty();
        var movil = Render<ContadorAsignacionesPendientes>(p => p.Add(c => c.TenantDelMenu, tenantDelMenu));
        movil.FindAll(".nav-asignaciones-pendientes").Should().BeEmpty();
        contador.Lecturas.Should().Be(2);
    }

    [Fact]
    public async Task Cambiar_de_contexto_borra_la_cifra_y_descarta_la_respuesta_en_vuelo()
    {
        var anterior = new TaskCompletionSource<int?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var nueva = new TaskCompletionSource<int?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var iniciada = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var contador = new ContadorMenuDePrueba(lectura => lectura switch
        {
            1 => Task.FromResult<int?>(3),
            2 => anterior.Task,
            _ => IniciarNuevaLectura()
        });
        Task<int?> IniciarNuevaLectura()
        {
            iniciada.SetResult();
            return nueva.Task;
        }

        var tenant = Guid.NewGuid();
        Services.AddLocalization();
        Services.AddSingleton<ITenantActual>(new TenantEfectivoDePrueba(tenant));
        Services.AddSingleton<IContadorAsignacionesPendientesMenu>(contador);
        Services.AddScoped<RefrescoContadoresMenu>();

        static Task<AuthenticationState> Contexto(string nombre) =>
            Task.FromResult(new AuthenticationState(new ClaimsPrincipal(
                new ClaimsIdentity([new Claim(ClaimTypes.Name, nombre)], "prueba"))));

        var menu = Render<CascadingValue<Task<AuthenticationState>>>(p => p
            .Add(c => c.Value, Contexto("Ana"))
            .AddChildContent<ContadorAsignacionesPendientes>(c => c.Add(x => x.TenantDelMenu, tenant)));
        const string selector = ".nav-asignaciones-pendientes";
        menu.Find(selector).TextContent.Should().Be("3");

        var refresco = Services.GetRequiredService<RefrescoContadoresMenu>();
        var publicados = new List<int?>();
        refresco.Actualizado += publicados.Add;
        await menu.InvokeAsync(refresco.Solicitar);
        contador.Lecturas.Should().Be(2);

        menu.Render(p => p
            .Add(c => c.Value, Contexto("Bea"))
            .AddChildContent<ContadorAsignacionesPendientes>(c => c.Add(x => x.TenantDelMenu, tenant)));
        menu.FindAll(selector).Should().BeEmpty();
        contador.Lecturas.Should().Be(2);

        anterior.SetResult(8);
        await iniciada.Task.WaitAsync(TimeSpan.FromSeconds(5));
        publicados.Should().BeEmpty();
        menu.FindAll(selector).Should().BeEmpty();

        nueva.SetResult(1);
        menu.WaitForAssertion(() => menu.Find(selector).TextContent.Should().Be("1"));
        await menu.InvokeAsync(() => { publicados.Should().Equal((int?)1); });
    }
}

internal sealed class ContadorMenuDePrueba(Func<int, Task<int?>>? leer = null) : IContadorAsignacionesPendientesMenu
{
    private int _lecturas;
    public int Lecturas => Volatile.Read(ref _lecturas);

    public Task<int?> ObtenerAsync(CancellationToken cancellationToken)
    {
        var lectura = Interlocked.Increment(ref _lecturas);
        return leer?.Invoke(lectura) ?? Task.FromResult<int?>(lectura);
    }
}
