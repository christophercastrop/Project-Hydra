using System.Data.Common;
using CaeManager.Application.Comunicaciones;
using CaeManager.Application.Comunicaciones.Queries.ObtenerConversaciones;
using CaeManager.Domain.Comunicaciones;
using CaeManager.Infrastructure.MultiTenancy;
using CaeManager.Infrastructure.Persistence;
using FluentAssertions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Xunit;

namespace CaeManager.IntegrationTests.Comunicaciones;

/// <summary>
/// R-07 (inventario de rendimiento del 2026-11-30): la bandeja de Comunicaciones resuelve lo de la página en un número fijo de
/// consultas (el calendario de plazos ya no se resuelve por conversación) y solo trae el cuerpo del último mensaje de cada
/// conversación para la vista previa, que sigue saliendo del mismo recorte de siempre.
/// </summary>
public class ObtenerConversacionesRendimientoTests : IAsyncLifetime
{
    [Fact]
    public async Task El_calendario_de_plazos_de_la_pagina_se_resuelve_en_una_sola_llamada_y_las_lecturas_no_crecen_con_la_pagina()
    {
        var (lecturasConUna, _) = await MedirPaginaAsync(1);
        await VaciarAsync();
        var (lecturasConVeinte, resolucion) = await MedirPaginaAsync(20);

        resolucion.ResolverPorConversacion.Should().Be(0, "el calendario no se resuelve hilo a hilo");
        resolucion.ResolverVarias.Should().Be(1, "una sola resolución agrupada para toda la página");
        lecturasConVeinte.Should().Be(lecturasConUna, "el número de consultas no depende de cuántas conversaciones trae la página");
    }

    [Fact]
    public async Task La_vista_previa_es_la_del_ultimo_mensaje_con_el_mismo_recorte_para_etiquetas_entidades_y_texto_largo()
    {
        var ahora = DateTime.UtcNow;
        await using (var contexto = CrearContexto())
        {
            Conversacion Hilo(string asunto, string anterior, string ultimo)
            {
                var conversacion = new Conversacion(asunto);
                conversacion.AgregarMensaje(DireccionMensaje.Entrante, CanalConversacion.Correo, "a@externo.test", anterior, ahora.AddMinutes(-30));
                conversacion.AgregarMensaje(DireccionMensaje.Entrante, CanalConversacion.Correo, "a@externo.test", ultimo, ahora.AddMinutes(-20));
                return conversacion;
            }

            contexto.Conversaciones.AddRange(
                Hilo("Etiquetas", "<p>Mensaje anterior que no se ve</p>", "<div><p>Hola <b>mundo</b></p>\r\n<br/>  adiós</div>"),
                Hilo("Entidades", "<p>Anterior</p>", "<p>Tarifa&nbsp;&amp;&lt;b&gt; 5&euro;</p>"),
                Hilo("Largo", "<p>Anterior</p>", "<p>" + new string('a', 200) + "</p>"),
                Hilo("Justo", "<p>Anterior</p>", "<p>" + new string('b', 140) + "</p>"),
                Hilo("Vacio", "<p>Anterior</p>", "<p> </p><br/>"));
            await contexto.SaveChangesAsync();
        }

        var resultado = await EjecutarAsync(new ObtenerConversacionesQuery());

        string Vista(string asunto) => resultado.Elementos.Single(c => c.Asunto == asunto).PreviewUltimoMensaje;
        Vista("Etiquetas").Should().Be("Hola mundo adiós");
        Vista("Entidades").Should().Be("Tarifa&nbsp;&amp;&lt;b&gt; 5&euro;", "las entidades no se decodifican: es el recorte de siempre");
        Vista("Largo").Should().Be(new string('a', 140) + "…");
        Vista("Justo").Should().Be(new string('b', 140));
        Vista("Vacio").Should().BeEmpty();
    }

    private async Task<(int Lecturas, ResolucionContada Resolucion)> MedirPaginaAsync(int conversaciones)
    {
        var inicio = DateTime.UtcNow.AddDays(-3);
        await using (var contexto = CrearContexto())
        {
            for (var i = 0; i < conversaciones; i++)
            {
                var conversacion = new Conversacion($"Hilo {i}");
                conversacion.AgregarMensaje(DireccionMensaje.Entrante, CanalConversacion.Correo, "contacto@externo.test", "<p>Uno</p>", inicio.AddMinutes(i));
                conversacion.AgregarMensaje(DireccionMensaje.Entrante, CanalConversacion.Correo, "contacto@externo.test", "<p>Dos</p>", inicio.AddMinutes(i + 1));
                contexto.Conversaciones.Add(conversacion);
            }
            await contexto.SaveChangesAsync();
        }

        var contador = new ContadorLecturas();
        var resolucion = new ResolucionContada();
        await using var lectura = CrearContexto(contador);
        var plazos = new PlazosConversacionService(resolucion,
            Microsoft.Extensions.Options.Options.Create(new CalendariosOperadorCaeOptions()));
        var handler = new ObtenerConversacionesQueryHandler(lectura, lectura, lectura, lectura, lectura, lectura, new AlcanceDatosServiceFalso(),
            new CurrentUserServiceFalso(rol: "GestorCae"), new TenantActualAmbiental { TenantId = _tenant }, LecturaConVisibilidadPruebas.Sobre(lectura), plazos);

        var resultado = await handler.Handle(new ObtenerConversacionesQuery(TamanoPagina: 20), CancellationToken.None);

        resultado.Elementos.Should().HaveCount(conversaciones);
        resultado.Elementos.Should().OnlyContain(c => c.VencimientoSlaUtc != null, "el instrumento: el calendario resuelto llega a la fila");
        return (contador.Lecturas, resolucion);
    }

    private async Task VaciarAsync()
    {
        await using var contexto = CrearContexto();
        await contexto.Database.ExecuteSqlRawAsync("""TRUNCATE TABLE "Conversaciones" CASCADE""");
    }

    private async Task<Application.Common.ResultadoPaginado<ConversacionListaDto>> EjecutarAsync(ObtenerConversacionesQuery query)
    {
        await using var contexto = CrearContexto();
        var handler = new ObtenerConversacionesQueryHandler(
            contexto, contexto, contexto, contexto, contexto, contexto, new AlcanceDatosServiceFalso(), new CurrentUserServiceFalso(rol: "GestorCae"),
            new TenantActualAmbiental { TenantId = _tenant }, LecturaConVisibilidadPruebas.Sobre(contexto));

        return await handler.Handle(query, CancellationToken.None);
    }

    private sealed class ResolucionContada : IContextoOperativoConversacionService
    {
        public int ResolverPorConversacion { get; private set; }
        public int ResolverVarias { get; private set; }

        public Task<OperacionDeConversacion?> ResolverAsync(Guid propietarioTenantId, Guid? clienteEmpresarialId, Guid? empresaId,
            CancellationToken cancellationToken)
        {
            ResolverPorConversacion++;
            return Task.FromResult<OperacionDeConversacion?>(new(propietarioTenantId, Guid.NewGuid()));
        }

        public Task<IReadOnlyDictionary<CoordenadasConversacion, OperacionDeConversacion?>> ResolverVariasAsync(
            Guid propietarioTenantId, IReadOnlyCollection<CoordenadasConversacion> coordenadas, CancellationToken cancellationToken)
        {
            ResolverVarias++;
            return Task.FromResult<IReadOnlyDictionary<CoordenadasConversacion, OperacionDeConversacion?>>(
                coordenadas.Distinct().ToDictionary(c => c, _ => (OperacionDeConversacion?)new(propietarioTenantId, Guid.NewGuid())));
        }

        public Task AvisarCriticaAsync(OperacionDeConversacion operacion, Guid eventoId, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("Una lectura de la bandeja nunca genera avisos.");
    }

    private sealed class ContadorLecturas : DbCommandInterceptor
    {
        private int _lecturas;

        public int Lecturas => _lecturas;

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _lecturas);
            return base.ReaderExecutingAsync(command, eventData, result, cancellationToken);
        }
    }

    private readonly string _cadenaConexion = BaseDatosPostgresDePruebas.CadenaConexionUnica();
    private readonly Guid _tenant = Guid.NewGuid();

    public async Task InitializeAsync()
    {
        await using var contexto = CrearContexto();
        await contexto.Database.MigrateAsync();
    }

    public Task DisposeAsync() => BaseDatosPostgresDePruebas.EliminarAsync(_cadenaConexion);

    private CaeManagerDbContext CrearContexto(ContadorLecturas? contador = null)
    {
        var tenantActual = new TenantActualAmbiental { TenantId = _tenant };
        var opciones = new DbContextOptionsBuilder<CaeManagerDbContext>()
            .UseNpgsql(_cadenaConexion, npgsql => npgsql.MigrationsAssembly("CaeManager.Migrations.PostgreSQL"))
            .AddInterceptors(new TenantSelladoInterceptor(tenantActual));
        if (contador is not null) opciones.AddInterceptors(contador);

        return new CaeManagerDbContext(opciones.Options, new EphemeralDataProtectionProvider(), tenantActual);
    }
}
