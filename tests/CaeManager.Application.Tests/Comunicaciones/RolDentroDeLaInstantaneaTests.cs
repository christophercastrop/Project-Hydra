using CaeManager.Application.Common;
using CaeManager.Application.Comunicaciones;
using CaeManager.Application.Plataforma;
using CaeManager.Domain.Plataforma;
using FluentAssertions;
using Xunit;

namespace CaeManager.Application.Tests.Comunicaciones;

/// <summary>
/// El rol efectivo se resuelve una vez por instantánea (<see cref="RolDentroDeLaInstantanea"/>) y solo dentro de ella: nada de
/// antes entra y nada de dentro sale, tampoco con un fallo, un reintento o una cancelación.
/// </summary>
public class RolDentroDeLaInstantaneaTests
{
    private readonly ComunicacionesQueryContextFalso _comunicaciones = new();
    private string? _rolEnLaBase = "GestorCae";
    private int _consultas;

    private Task<string?> RolAsync(object? clave = null) => RolDentroDeLaInstantanea.ResolverAsync(clave ?? "clave", () =>
    {
        _consultas++;
        return Task.FromResult(_rolEnLaBase);
    });

    private LecturaConVisibilidad Pieza()
    {
        var sesion = new SinSesionPrivilegiada();
        return new LecturaConVisibilidad(_comunicaciones, new SinAlcance(), [], sesion, sesion, MemoriasDePrueba.Crear());
    }

    private Task<T> LeerAsync<T>(Func<Task<T>> lectura, T sinAcceso, CancellationToken cancellationToken = default) =>
        Pieza().EjecutarAsync(_ => lectura(), sinAcceso, cancellationToken);

    [Fact]
    public async Task Dentro_de_la_instantanea_se_pregunta_una_vez_y_fuera_cada_vez()
    {
        await RolAsync();
        await RolAsync();
        _consultas.Should().Be(2, "control: sin instantánea no hay memoria");

        await LeerAsync(async () => $"{await RolAsync()} {await RolAsync()} {await RolAsync()}", "");

        _consultas.Should().Be(3);
    }

    [Fact]
    public async Task No_usa_lo_resuelto_antes_de_abrir_ni_deja_nada_al_salir()
    {
        await RolAsync();
        _rolEnLaBase = null; // Revocado entre la guarda de la petición y la instantánea.

        (await LeerAsync(() => RolAsync(), "sin leer")).Should().BeNull();

        _rolEnLaBase = "Consulta";
        (await RolAsync()).Should().Be("Consulta");
        (await LeerAsync(() => RolAsync(), "sin leer")).Should().Be("Consulta", "la segunda instantánea empieza vacía");
    }

    [Fact]
    public async Task Un_rol_nulo_tambien_se_recuerda_y_no_lo_mejora_una_segunda_pregunta()
    {
        _rolEnLaBase = null;

        var roles = await LeerAsync<string?[]>(async () =>
        {
            var primero = await RolAsync();
            _rolEnLaBase = "Administrador";
            return [primero, await RolAsync()];
        }, []);

        roles.Should().Equal(null, null);
    }

    [Fact]
    public async Task Cada_reintento_lo_vuelve_a_resolver()
    {
        _comunicaciones.IntentosDeLaInstantaneaEstricta = 2;
        var roles = new List<string?>();

        await LeerAsync(async () =>
        {
            roles.Add(await RolAsync());
            roles.Add(await RolAsync());
            _rolEnLaBase = null;
            return 0;
        }, 0);

        roles.Should().Equal("GestorCae", "GestorCae", null, null);
        _consultas.Should().Be(2);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Un_fallo_o_una_cancelacion_tambien_lo_descartan(bool cancelada)
    {
        var ejecutar = () => LeerAsync<string?>(async () =>
        {
            await RolAsync();
            throw cancelada ? new OperationCanceledException() : new InvalidOperationException();
        }, null);
        await ejecutar.Should().ThrowAsync<Exception>();

        _rolEnLaBase = null;

        (await RolAsync()).Should().BeNull();
    }

    [Fact]
    public async Task Una_resolucion_que_falla_no_se_recuerda()
    {
        var rol = await LeerAsync(async () =>
        {
            var falla = () => RolDentroDeLaInstantanea.ResolverAsync<string?>("clave", () => throw new InvalidOperationException());
            await falla.Should().ThrowAsync<InvalidOperationException>();
            return await RolAsync();
        }, null);

        rol.Should().Be("GestorCae");
    }

    [Fact]
    public async Task Otra_clave_se_resuelve_aparte()
    {
        await LeerAsync(async () =>
        {
            await RolAsync(("Tenant A", "usuario"));
            await RolAsync(("Tenant B", "usuario"));
            return await RolAsync(("Tenant A", "usuario"));
        }, null);

        _consultas.Should().Be(2);
    }

    [Fact]
    public async Task Una_lectura_anidada_empieza_vacia_y_al_cerrarse_vuelve_la_de_fuera()
    {
        var roles = await LeerAsync<string?[]>(async () =>
        {
            var fuera = await RolAsync();
            _rolEnLaBase = "Consulta";
            var anidada = await LeerAsync(() => RolAsync(), null);
            return [fuera, anidada, await RolAsync()];
        }, []);

        roles.Should().Equal("GestorCae", "Consulta", "GestorCae");
    }

    /// <summary>Una tarea lanzada dentro hereda el marco con el contexto de ejecución; cerrado, ya no le sirve ni le guarda nada.</summary>
    [Fact]
    public async Task Una_tarea_que_sobrevive_a_la_instantanea_no_reutiliza_nada()
    {
        var salida = new TaskCompletionSource();
        Task<string?[]> rezagada = null!;
        await LeerAsync(async () =>
        {
            await RolAsync();
            rezagada = Task.Run(async () =>
            {
                await salida.Task;
                var primero = await RolAsync();
                _rolEnLaBase = "Consulta";
                return new[] { primero, await RolAsync() };
            });
            return 0;
        }, 0);
        _rolEnLaBase = null;

        salida.SetResult();

        (await rezagada).Should().Equal(null, "Consulta");
    }

    private sealed class SinAlcance : IInvalidadorAlcance
    {
        public void Invalidar() { }
    }

    private sealed class SinSesionPrivilegiada : ISesionPrivilegiadaActual, ICoordenadaSesionPrivilegiada
    {
        public bool HaySeleccionada => false;
        public Task<SesionPrivilegiadaActiva?> ObtenerAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<SesionPrivilegiadaActiva?>(null);
        public Task<SesionPrivilegiadaActiva?> RevalidarAsync(CancellationToken cancellationToken = default) =>
            ObtenerAsync(cancellationToken);
    }
}