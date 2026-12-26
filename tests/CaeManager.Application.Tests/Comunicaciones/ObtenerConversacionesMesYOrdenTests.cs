using CaeManager.Application.Common;
using CaeManager.Application.Comunicaciones.Queries.ObtenerConversaciones;
using CaeManager.Application.Gestiones;
using CaeManager.Application.Tests.Clientes;
using CaeManager.Application.Tests.Common;
using CaeManager.Application.Tests.Documentos;
using CaeManager.Application.Tests.Integraciones;
using CaeManager.Application.Tests.Plantillas;
using CaeManager.Application.Visitas;
using CaeManager.Domain.Comunicaciones;
using CaeManager.Domain.Gestiones;
using CaeManager.Domain.Visitas;
using FluentAssertions;

namespace CaeManager.Application.Tests.Comunicaciones;

/// <summary>
/// El filtro «Mes» de la lista de conversaciones es el mes peninsular, el de la fecha que enseña la tabla, y a igual fecha decide el
/// Id para que cada conversación salga en una sola página. La traducción a SQL la prueba la suite de integración.
/// </summary>
public class ObtenerConversacionesMesYOrdenTests
{
    private readonly ComunicacionesQueryContextFalso _comunicaciones = new();

    private ObtenerConversacionesQueryHandler Handler() => new(
        new EmpresasQueryContextFalso(), _comunicaciones, new IntegracionesQueryContextFalso(), new CentrosQueryContextFalso(),
        new GestionesVacias(), new VisitasVacias(), new AlcanceDatosServiceFalso(), new CurrentUserServiceFalso(Guid.NewGuid(), "GestorCae"),
        new SinTenant(), LecturaConVisibilidadPruebas.Sobre(_comunicaciones));

    private Guid ConversacionDe(DateTime fechaUtc)
    {
        var conversacion = new Conversacion("Asunto");
        conversacion.AgregarMensaje(
            DireccionMensaje.Entrante, CanalConversacion.Correo, "alguien@example.invalid", "<p>Hola</p>", fechaUtc: fechaUtc);
        conversacion.AlinearFechaConLosMensajes();
        _comunicaciones.ListaConversaciones.Add(conversacion);
        return conversacion.Id;
    }

    [Theory]
    [InlineData("2026-09-30T21:59:59Z", 9)] // 23:59:59 del 30 de septiembre en Madrid (UTC+2)
    [InlineData("2026-09-30T22:00:00Z", 10)] // 00:00:00 del 1 de octubre
    [InlineData("2026-10-31T22:59:59Z", 10)] // 23:59:59 del 31 de octubre (UTC+1, tras el cambio de hora)
    [InlineData("2026-10-31T23:00:00Z", 11)] // 00:00:00 del 1 de noviembre
    public async Task El_mes_es_el_de_la_fecha_peninsular(string instante, int mes)
    {
        var id = ConversacionDe(DateTimeOffset.Parse(instante, System.Globalization.CultureInfo.InvariantCulture).UtcDateTime);

        for (var pedido = 9; pedido <= 11; pedido++)
        {
            var resultado = await Handler().Handle(new ObtenerConversacionesQuery(Anio: 2026, Mes: pedido), CancellationToken.None);
            resultado.Elementos.Select(c => c.Id).Should().Equal(pedido == mes ? [id] : Array.Empty<Guid>(), $"se pide el mes {pedido}");
        }
    }

    [Fact]
    public async Task El_ultimo_instante_del_ano_no_pasa_al_siguiente()
    {
        var id = ConversacionDe(new DateTime(2026, 12, 31, 23, 0, 0, DateTimeKind.Utc)); // 00:00 del 1 de enero de 2027 en Madrid

        var diciembre = await Handler().Handle(new ObtenerConversacionesQuery(Anio: 2026, Mes: 12), CancellationToken.None);
        var enero = await Handler().Handle(new ObtenerConversacionesQuery(Anio: 2027, Mes: 1), CancellationToken.None);

        diciembre.TotalElementos.Should().Be(0);
        enero.Elementos.Should().ContainSingle().Which.Id.Should().Be(id);
    }

    [Theory]
    [InlineData(2026, 13)]
    [InlineData(2026, 0)]
    [InlineData(0, 5)]
    [InlineData(9999, 12)]
    public async Task Un_mes_que_no_existe_da_la_lista_vacia_y_no_un_error(int anio, int mes)
    {
        ConversacionDe(new DateTime(2026, 11, 20, 9, 0, 0, DateTimeKind.Utc));

        var resultado = await Handler().Handle(new ObtenerConversacionesQuery(Anio: anio, Mes: mes), CancellationToken.None);

        resultado.TotalElementos.Should().Be(0);
    }

    [Fact]
    public async Task A_igual_fecha_decide_el_Id_y_cada_conversacion_sale_en_una_sola_pagina()
    {
        var ids = Enumerable.Range(0, 6).Select(_ => ConversacionDe(new DateTime(2026, 11, 20, 9, 0, 0, DateTimeKind.Utc))).ToList();
        _comunicaciones.ListaConversaciones.Sort((a, b) => a.Id.CompareTo(b.Id));

        var vistas = new List<Guid>();
        for (var pagina = 1; pagina <= 3; pagina++)
        {
            var resultado = await Handler().Handle(new ObtenerConversacionesQuery(Pagina: pagina, TamanoPagina: 2), CancellationToken.None);
            vistas.AddRange(resultado.Elementos.Select(c => c.Id));
        }

        vistas.Should().Equal(ids.OrderDescending());
    }

    private sealed class VisitasVacias : IVisitasQueryContext
    {
        public IQueryable<Visita> Visitas => new TestAsyncQueryable<Visita>(new List<Visita>().AsQueryable());
        public IQueryable<VisitaTrabajador> VisitasTrabajadores => throw new NotSupportedException();
    }

    private sealed class GestionesVacias : IGestionesQueryContext
    {
        public IQueryable<Gestion> Gestiones => new TestAsyncQueryable<Gestion>(new List<Gestion>().AsQueryable());
        public IQueryable<GestionAutomatica> GestionesAutomaticas => throw new NotSupportedException();
        public IQueryable<PasoGestionAutomatica> PasosGestionAutomatica => throw new NotSupportedException();
    }

    private sealed class SinTenant : ITenantActual
    {
        public Guid? TenantId => null;
    }
}
