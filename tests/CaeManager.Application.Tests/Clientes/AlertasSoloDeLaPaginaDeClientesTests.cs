using CaeManager.Application.Alertas;
using CaeManager.Application.Alertas.Queries.ObtenerAlertas;
using CaeManager.Application.Asignaciones;
using CaeManager.Application.Centros;
using CaeManager.Application.Clientes.Queries.ObtenerClientes;
using CaeManager.Application.Tests.Documentos;
using CaeManager.Application.Tests.Plantillas;
using CaeManager.Application.Tests.Proyectos;
using CaeManager.Application.Tests.Reportes;
using CaeManager.Domain.Asignaciones;
using CaeManager.Domain.Centros;
using CaeManager.Domain.Common;
using CaeManager.Domain.Configuracion;
using CaeManager.Domain.Documentos;
using CaeManager.Domain.Empresas;
using FluentAssertions;
using MediatR;

namespace CaeManager.Application.Tests.Clientes;

/// <summary>
/// R-10b del inventario de rendimiento del 2026-11-30: la lista de Clientes empresariales ya pagina en SQL, pero en cada página
/// calculaba las alertas de todo el Tenant. Sin filtro ni orden por Estado documental, ahora pide solo las de los Clientes
/// empresariales de la página (<see cref="ObtenerAlertasQuery.IdsDeClientesEmpresariales"/>), con el handler REAL de alertas detrás: lo que
/// se fija es que el resultado de cada fila es el mismo y que la consulta recibe solo los Ids de la página.
///
/// <para>
/// Siembra: cinco Clientes empresariales (A…E) con un Centro cada uno y, a 2 por página, tres páginas. A tiene un vencido, B un
/// urgente, C un próximo, D un Trabajador sin documento (Faltante) y E un vencido (fuera de las dos primeras páginas). El
/// Trabajador «viajero» tiene Asignación a A (antigua) y a E (reciente): su vencido es del Cliente empresarial principal, E, y no
/// de A aunque sea candidato por su Asignación a A. Con el alcance acotado (E no visible) su principal es A.
/// </para>
/// </summary>
public class AlertasSoloDeLaPaginaDeClientesTests
{
    private static readonly DateOnly Hoy = DiaDeNegocio.Hoy();

    private sealed class Escenario
    {
        public MundoAcreditaciones Mundo { get; } = new();
        public EmpresasQueryContextFalso Empresas { get; } = new();
        public ContactosAgendaQueryContextFalso Contactos { get; } = new();
        public ConfiguracionQueryContextFalso Configuracion { get; } = new();
        public ProyectosQueryContextFalso Proyectos { get; } = new();
        public Empresa A { get; } = Cliente("Cliente A");
        public Empresa B { get; } = Cliente("Cliente B");
        public Empresa C { get; } = Cliente("Cliente C");
        public Empresa D { get; } = Cliente("Cliente D");
        public Empresa E { get; } = Cliente("Cliente E");
        public List<Guid> TrabajadoresVisibles { get; }
        public List<Guid> CentrosVisibles { get; }
        private readonly TipoDocumento tipo;

        public Escenario()
        {
            Configuracion.ListaParametrosSistema.Add(new ParametroSistema(30, 7));
            Empresas.ListaEmpresas.AddRange([A, B, C, D, E]);

            tipo = Mundo.Tipo(RequisitoDocumental.Si, nombre: "Formación PRL");
            var centroA = CentroDe(A);
            var centroB = CentroDe(B);
            var centroC = CentroDe(C);
            var centroD = CentroDe(D);
            var centroE = CentroDe(E);

            var deA = TrabajadorConDocumento(tipo, centroA, -2);
            var deB = TrabajadorConDocumento(tipo, centroB, 3);
            var deC = TrabajadorConDocumento(tipo, centroC, 20);
            // Sin documento de un Tipo exigido: una alerta Faltante en el Centro de D.
            var deD = Mundo.Trabajador();
            Asignar(deD, centroD, new DateOnly(2026, 1, 1));
            var deE = TrabajadorConDocumento(tipo, centroE, -5);

            // El viajero: Asignación antigua a A y reciente a E. Su Cliente empresarial principal es E.
            var viajero = TrabajadorConDocumento(tipo, centroA, -9);
            Asignar(viajero, centroE, new DateOnly(2026, 6, 1));

            // Un documento vencido de Empresa: no tiene Cliente empresarial al que atribuirse.
            var propia = new Empresa("Empresa propia");
            Empresas.ListaEmpresas.Add(propia);
            var seguro = Mundo.Tipo(RequisitoDocumental.Si, AmbitoAplicacion.Empresa, "Seguro");
            Mundo.DocumentosContexto.ListaDocumentos.Add(
                Documento.DeEmpresa(propia.Id, seguro.Id, Hoy.AddYears(-1), VigenciaDocumento.VenceEl(Hoy.AddDays(-1))));

            // Alcance acotado de la cartera del Gestor CAE: sin E (ni su Centro ni su Trabajador).
            TrabajadoresVisibles = [deA.Id, deB.Id, deC.Id, deD.Id, viajero.Id];
            CentrosVisibles = [centroA.Id, centroB.Id, centroC.Id, centroD.Id];
        }

        /// <summary>
        /// Lo que el alcance acotado deja fuera dentro de A: un segundo Centro de A no visible, con un Trabajador visible sin
        /// documento (sería una alerta Faltante), y un Trabajador no visible asignado al Centro visible de A con un documento
        /// vencido (sería una alerta de vigencia de A). Solo lo siembra quien lo prueba: cambia las cifras del resto.
        /// </summary>
        public (Centro CentroNoVisible, Domain.Trabajadores.Trabajador TrabajadorNoVisible) SembrarFueraDelAlcanceDentroDeA()
        {
            var centroNoVisible = CentroDe(A, "Centro no visible de Cliente A");
            var visibleSinDocumento = Mundo.Trabajador();
            Asignar(visibleSinDocumento, centroNoVisible, new DateOnly(2026, 1, 1));
            TrabajadoresVisibles.Add(visibleSinDocumento.Id);

            var centroVisibleDeA = Mundo.CentrosContexto.ListaCentros.Single(c => c.Nombre == "Centro de Cliente A");
            var trabajadorNoVisible = TrabajadorConDocumento(tipo, centroVisibleDeA, -4);
            return (centroNoVisible, trabajadorNoVisible);
        }

        /// <summary>
        /// Un Trabajador con Asignación antigua a B y reciente a C (su principal), con un documento que por su fecha vence en 20 días
        /// y que en el Centro de B, por su periodicidad, venció ayer.
        /// </summary>
        public Documento SembrarPlazoQueAdelantaElCentroDeB()
        {
            const int meses = 48;
            var aptitud = Mundo.Tipo(RequisitoDocumental.No, nombre: "Aptitud");
            var centroDeB = Mundo.CentrosContexto.ListaCentros.Single(c => c.ClienteId == B.Id);
            Mundo.TiposDocumentoContexto.ListaTiposDocumentoCentros.Add(
                new TipoDocumentoCentro(aptitud.Id, centroDeB.Id, periodicidadEspecialMeses: meses));
            var trabajador = Mundo.Trabajador();
            Asignar(trabajador, centroDeB, new DateOnly(2026, 1, 1));
            Asignar(trabajador, Mundo.CentrosContexto.ListaCentros.Single(c => c.ClienteId == C.Id), new DateOnly(2026, 6, 1));
            var documento = Documento.DeTrabajador(
                trabajador.Id, aptitud.Id, Hoy.AddDays(-1).AddMonths(-meses), VigenciaDocumento.VenceEl(Hoy.AddDays(20)));
            Mundo.DocumentosContexto.ListaDocumentos.Add(documento);
            return documento;
        }

        /// <summary>Un Centro cuyo Cliente empresarial no se lee (no está entre las Empresas), con un Trabajador sin documento.</summary>
        public Guid SembrarCentroDeEmpresaNoLeida()
        {
            var clienteNoLeido = Guid.NewGuid();
            var centro = new Centro(clienteNoLeido, Guid.NewGuid(), "Centro de una Empresa no leída");
            Mundo.CentrosContexto.ListaCentros.Add(centro);
            Asignar(Mundo.Trabajador(), centro, new DateOnly(2026, 1, 1));
            return clienteNoLeido;
        }

        private static Empresa Cliente(string razonSocial) => Empresa.CrearComoCliente(razonSocial, "B12345674", false, null, null);

        private Centro CentroDe(Empresa cliente, string? nombre = null)
        {
            var centro = new Centro(cliente.Id, Guid.NewGuid(), nombre ?? "Centro de " + cliente.RazonSocial);
            Mundo.CentrosContexto.ListaCentros.Add(centro);
            return centro;
        }

        private void Asignar(Domain.Trabajadores.Trabajador trabajador, Centro centro, DateOnly fechaAlta) =>
            Mundo.AsignacionesContexto.ListaAsignaciones.Add(new Asignacion(trabajador.Id, centro.Id, fechaAlta));

        private Domain.Trabajadores.Trabajador TrabajadorConDocumento(TipoDocumento tipo, Centro centro, int diasAlVencimiento)
        {
            var trabajador = Mundo.Trabajador();
            Asignar(trabajador, centro, new DateOnly(2026, 1, 1));
            Mundo.DocumentosContexto.ListaDocumentos.Add(Documento.DeTrabajador(
                trabajador.Id, tipo.Id, Hoy.AddYears(-1), VigenciaDocumento.VenceEl(Hoy.AddDays(diasAlVencimiento))));
            return trabajador;
        }

        public AlcanceDatosServiceFalso Alcance(bool acotado) => acotado
            ? new AlcanceDatosServiceFalso(
                tieneAccesoTotal: false, clienteIdsVisibles: [A.Id, B.Id, C.Id, D.Id],
                trabajadorIdsVisibles: TrabajadoresVisibles, centroIdsVisibles: CentrosVisibles)
            : new AlcanceDatosServiceFalso();

        public ObtenerAlertasQueryHandler Alertas(AlcanceDatosServiceFalso alcance) => new(
            Configuracion, Mundo.DocumentosContexto, Mundo.TiposDocumentoContexto, Mundo.TrabajadoresContexto,
            Mundo.AsignacionesContexto, Mundo.CentrosContexto, Empresas,
            new ResolverClientePrincipalService(Mundo.AsignacionesContexto, Mundo.CentrosContexto, Empresas), alcance,
            new DocumentosFaltantesService(Mundo.TiposDocumentoContexto, Mundo.DocumentosContexto, Mundo.CentrosContexto),
            Proyectos, Proyectos);

        public ObtenerClientesQueryHandler Clientes(AlcanceDatosServiceFalso alcance, MediadorDeAlertas mediador) =>
            new(Empresas, Contactos, Mundo.CentrosContexto, mediador, alcance, new CalculoSinCentros());
    }

    /// <summary>Atiende solo <see cref="ObtenerAlertasQuery"/>, con el handler real, y anota cada consulta que recibe.</summary>
    private sealed class MediadorDeAlertas(ObtenerAlertasQueryHandler alertas) : IMediator
    {
        public List<ObtenerAlertasQuery> Consultas { get; } = [];

        public async Task<TResponse> Send<TResponse>(IRequest<TResponse> request, CancellationToken cancellationToken = default)
        {
            if (request is not ObtenerAlertasQuery consulta)
                throw new NotSupportedException($"MediadorDeAlertas no atiende {request.GetType().Name}.");

            Consultas.Add(consulta);
            return (TResponse)(object)await alertas.Handle(consulta, cancellationToken);
        }

        public Task Send<TRequest>(TRequest request, CancellationToken cancellationToken = default) where TRequest : IRequest => throw new NotSupportedException();
        public Task<object?> Send(object request, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public IAsyncEnumerable<TResponse> CreateStream<TResponse>(IStreamRequest<TResponse> request, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public IAsyncEnumerable<object?> CreateStream(object request, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task Publish(object notification, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task Publish<TNotification>(TNotification notification, CancellationToken cancellationToken = default) where TNotification : INotification => throw new NotSupportedException();
    }

    /// <summary>Ningún Centro bloqueado por la plataforma: no es lo que se prueba aquí.</summary>
    private sealed class CalculoSinCentros : ICalculoEstadoCentroService
    {
        public Task<IReadOnlyDictionary<Guid, ResultadoEstadoCentro>> CalcularAsync(IReadOnlyList<Guid> centroIds, CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyDictionary<Guid, ResultadoEstadoCentro>>(new Dictionary<Guid, ResultadoEstadoCentro>());
        public Task<IReadOnlyDictionary<Guid, FraccionCumplimiento>> CalcularCumplimientoAsync(IReadOnlyList<Guid> centroIds, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<IReadOnlyList<ParDocumentalExigido>> ObtenerParesExigidosAsync(IReadOnlyList<Guid> centroIds, CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<IReadOnlyList<ParDocumentalDeEmpresaExigido>> ObtenerParesDeEmpresaExigidosAsync(
            IReadOnlyList<Guid> centroIds, CancellationToken cancellationToken) => throw new NotSupportedException();
    }

    // ------------------------------------------------ las mismas alertas por Cliente empresarial que calculando las de todos

    [Theory]
    [InlineData(false, 1, 2)]
    [InlineData(true, 2, 0)]
    public async Task Cada_fila_de_cada_pagina_muestra_las_mismas_alertas_que_calculando_las_de_todo_el_alcance(
        bool alcanceAcotado, int vencidosDeA, int vencidosDeE)
    {
        var escenario = new Escenario();
        var alcance = escenario.Alcance(alcanceAcotado);
        var todas = await escenario.Alertas(alcance).Handle(new ObtenerAlertasQuery(), CancellationToken.None);

        // Referencia: el camino que sigue calculando las alertas de todo el alcance (orden por Estado documental).
        var referencia = (await escenario.Clientes(alcance, new MediadorDeAlertas(escenario.Alertas(alcance))).Handle(
                new ObtenerClientesQuery(null, null, TamanoPagina: 100, OrdenarPor: nameof(ClienteListaDto.EstadoDocumentalPeor),
                    ConDesgloseDocumental: true), CancellationToken.None))
            .Elementos.ToDictionary(c => c.Id);

        var filas = new List<ClienteListaDto>();
        for (var pagina = 1; pagina <= 3; pagina++)
        {
            var mediador = new MediadorDeAlertas(escenario.Alertas(alcance));
            var resultado = await escenario.Clientes(alcance, mediador).Handle(
                new ObtenerClientesQuery(null, null, Pagina: pagina, TamanoPagina: 2, ConDesgloseDocumental: true), CancellationToken.None);
            filas.AddRange(resultado.Elementos);
        }

        filas.Should().HaveCount(referencia.Count, "las tres páginas juntas son toda la lista");
        foreach (var fila in filas)
        {
            var esperada = referencia[fila.Id];
            var deLaFila = todas.Where(a => a.ClienteId == fila.Id).ToList();

            fila.Recuento.Should().Be(RecuentoAlertasClienteDto.De(deLaFila), fila.RazonSocial);
            fila.IncidenciasTotales.Should().Be(deLaFila.Count, fila.RazonSocial);
            fila.EstadoDocumentalPeor.Should().Be(esperada.EstadoDocumentalPeor, fila.RazonSocial);
            fila.EstadoDocumentalCantidad.Should().Be(esperada.EstadoDocumentalCantidad, fila.RazonSocial);
            fila.Recuento.Should().Be(esperada.Recuento, fila.RazonSocial);
            fila.Incidencias.Select(i => i.Clave).Should().Equal(esperada.Incidencias.Select(i => i.Clave), fila.RazonSocial);
        }

        // La siembra no es vacía: la atribución del viajero y las alertas fuera de la página se ven en las cifras.
        FilaDe(filas, "Cliente A").Recuento.Vencidos.Should().Be(vencidosDeA, "el viajero cuenta en su Cliente empresarial principal");
        FilaDe(filas, "Cliente B").Recuento.PorVencer.Should().Be(1);
        FilaDe(filas, "Cliente C").Recuento.PorVencer.Should().Be(1);
        FilaDe(filas, "Cliente D").Recuento.Pendientes.Should().Be(1, "el Trabajador sin documento da una alerta Faltante");
        if (!alcanceAcotado)
            FilaDe(filas, "Cliente E").Recuento.Vencidos.Should().Be(vencidosDeE);
    }

    /// <summary>El plazo de un Centro cuenta en su Cliente empresarial y lo nombra; el principal conserva su aviso por la fecha propia.</summary>
    [Theory]
    [InlineData(null)]
    [InlineData(nameof(ClienteListaDto.EstadoDocumentalPeor))]
    public async Task El_plazo_que_adelanta_un_Centro_va_a_la_fila_de_su_Cliente_empresarial(string? ordenarPor)
    {
        var escenario = new Escenario();
        var documento = escenario.SembrarPlazoQueAdelantaElCentroDeB();
        var alcance = escenario.Alcance(acotado: false);

        var filas = (await escenario.Clientes(alcance, new MediadorDeAlertas(escenario.Alertas(alcance))).Handle(
            new ObtenerClientesQuery(null, null, TamanoPagina: 100, OrdenarPor: ordenarPor, ConDesgloseDocumental: true),
            CancellationToken.None)).Elementos;

        var enB = FilaDe(filas, "Cliente B").Incidencias.Single(i => i.DocumentoId == documento.Id);
        enB.Estado.Should().Be(EstadoDocumento.Vencido);
        enB.FechaVencimiento.Should().Be(Hoy.AddDays(-1));
        enB.Adelanto!.Centros.Should().ContainSingle().Which.CentroNombre.Should().Be("Centro de Cliente B");
        var enC = FilaDe(filas, "Cliente C").Incidencias.Single(i => i.DocumentoId == documento.Id);
        enC.Estado.Should().Be(EstadoDocumento.Proximo);
        enC.FechaVencimiento.Should().Be(Hoy.AddDays(20));
        enC.Adelanto.Should().BeNull("ningún Centro de C adelanta el plazo");
    }

    private static ClienteListaDto FilaDe(IEnumerable<ClienteListaDto> filas, string razonSocial) =>
        filas.Single(f => f.RazonSocial == razonSocial);

    // ------------------------------------------------ la consulta de alertas recibe solo los Ids de la página

    [Fact]
    public async Task La_consulta_de_alertas_recibe_solo_los_Ids_de_los_Clientes_de_la_pagina()
    {
        var escenario = new Escenario();
        var alcance = escenario.Alcance(acotado: false);
        var mediador = new MediadorDeAlertas(escenario.Alertas(alcance));

        var resultado = await escenario.Clientes(alcance, mediador).Handle(
            new ObtenerClientesQuery(null, null, Pagina: 2, TamanoPagina: 2), CancellationToken.None);

        resultado.Elementos.Select(c => c.RazonSocial).Should().Equal("Cliente C", "Cliente D");
        var consulta = mediador.Consultas.Should().ContainSingle("una sola consulta de alertas por página").Subject;
        consulta.IdsDeClientesEmpresariales.Should().BeEquivalentTo([escenario.C.Id, escenario.D.Id], "solo los de la página, ni los de otras ni todos");
    }

    [Fact]
    public async Task Una_pagina_vacia_no_pide_alertas()
    {
        var escenario = new Escenario();
        var alcance = escenario.Alcance(acotado: false);
        var mediador = new MediadorDeAlertas(escenario.Alertas(alcance));

        var resultado = await escenario.Clientes(alcance, mediador).Handle(
            new ObtenerClientesQuery(null, null, Pagina: 9, TamanoPagina: 2), CancellationToken.None);

        resultado.Elementos.Should().BeEmpty();
        mediador.Consultas.Should().BeEmpty();
    }

    [Theory]
    [InlineData(nameof(ClienteListaDto.EstadoDocumentalPeor), false, false)]
    [InlineData(null, true, false)]
    [InlineData(null, false, true)]
    public async Task Ordenar_filtrar_o_contar_por_Estado_documental_sigue_necesitando_las_alertas_de_todo_el_alcance(
        string? ordenarPor, bool filtrarPorEstado, bool conRecuentos)
    {
        var escenario = new Escenario();
        var alcance = escenario.Alcance(acotado: false);
        var mediador = new MediadorDeAlertas(escenario.Alertas(alcance));

        await escenario.Clientes(alcance, mediador).Handle(
            new ObtenerClientesQuery(
                null, null, EstadoDocumental: filtrarPorEstado ? EstadoDocumento.Vencido : null, Pagina: 1, TamanoPagina: 2,
                OrdenarPor: ordenarPor, ConRecuentosPorEstado: conRecuentos), CancellationToken.None);

        mediador.Consultas.Should().ContainSingle().Which.IdsDeClientesEmpresariales.Should().BeNull(
            "el estado decide qué Clientes empresariales hay y en qué página caen");
    }

    // ------------------------------------------------ el filtro de ObtenerAlertasQuery, sin cambiar qué es una alerta

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task El_filtro_por_Clientes_devuelve_las_alertas_de_esos_Clientes_en_el_mismo_orden_que_sin_filtro(bool alcanceAcotado)
    {
        var escenario = new Escenario();
        var handler = escenario.Alertas(escenario.Alcance(alcanceAcotado));
        var todas = await handler.Handle(new ObtenerAlertasQuery(), CancellationToken.None);
        var ids = new[] { escenario.A.Id, escenario.B.Id, escenario.D.Id };

        var filtradas = await handler.Handle(new ObtenerAlertasQuery(ids), CancellationToken.None);

        filtradas.Should().Equal(todas.Where(a => a.ClienteId is { } cliente && ids.Contains(cliente)));
        filtradas.Should().OnlyContain(a => a.ClienteId != null && ids.Contains(a.ClienteId.Value));
        filtradas.Count(a => a.Estado == EstadoDocumento.Faltante).Should().Be(1, "la Faltante de D sale del Centro de D");
        filtradas.Count(a => a.Estado == EstadoDocumento.Vencido).Should().Be(alcanceAcotado ? 2 : 1,
            "el vencido del viajero es de A solo si su Asignación a E no es visible");
        if (!alcanceAcotado)
            todas.Should().Contain(a => a.TrabajadorId == null, "la siembra incluye una alerta de Empresa, que el filtro no devuelve; con el alcance acotado la Empresa propia no es visible");
    }

    [Fact]
    public async Task Sin_filtro_o_con_filtro_vacio_el_comportamiento_es_el_de_siempre()
    {
        var escenario = new Escenario();
        var handler = escenario.Alertas(escenario.Alcance(acotado: false));

        var sinFiltro = await handler.Handle(new ObtenerAlertasQuery(), CancellationToken.None);
        var vacio = await handler.Handle(new ObtenerAlertasQuery([]), CancellationToken.None);

        sinFiltro.Should().HaveCount(7, "A, B, C y E uno cada uno, el viajero (de E), la Faltante de D y el vencido de Empresa");
        vacio.Should().BeEmpty("sin Clientes empresariales no hay alertas que atribuirles");
    }

    [Fact]
    public async Task El_filtro_por_Clientes_estrecha_dentro_del_alcance_y_no_trae_Centros_ni_Trabajadores_fuera_de_el()
    {
        var escenario = new Escenario();
        var (centroNoVisible, trabajadorNoVisible) = escenario.SembrarFueraDelAlcanceDentroDeA();
        var handler = escenario.Alertas(escenario.Alcance(acotado: true));
        var todas = await handler.Handle(new ObtenerAlertasQuery(), CancellationToken.None);

        var filtradas = await handler.Handle(new ObtenerAlertasQuery([escenario.A.Id]), CancellationToken.None);

        filtradas.Should().NotContain(a => a.CentroId == centroNoVisible.Id,
            "los Centros de A se cruzan con los Centros visibles: el no visible no da su alerta Faltante");
        filtradas.Should().NotContain(a => a.TrabajadorId == trabajadorNoVisible.Id,
            "los Trabajadores asignados a A se cruzan con los Trabajadores visibles: el no visible no da su vencido");
        filtradas.Should().Equal(todas.Where(a => a.ClienteId == escenario.A.Id));
        filtradas.Count(a => a.Estado == EstadoDocumento.Vencido).Should().Be(2, "los dos vencidos visibles de A siguen saliendo");
    }

    [Fact]
    public async Task El_filtro_por_Clientes_no_trae_la_alerta_Faltante_de_un_Cliente_que_no_se_pidio()
    {
        var escenario = new Escenario();
        var handler = escenario.Alertas(escenario.Alcance(acotado: false));
        var todas = await handler.Handle(new ObtenerAlertasQuery(), CancellationToken.None);
        todas.Should().Contain(a => a.Estado == EstadoDocumento.Faltante && a.ClienteId == escenario.D.Id,
            "la siembra tiene la Faltante de D");

        var filtradas = await handler.Handle(
            new ObtenerAlertasQuery([escenario.A.Id, escenario.B.Id, escenario.C.Id]), CancellationToken.None);

        filtradas.Should().NotContain(a => a.Estado == EstadoDocumento.Faltante, "D no se pidió");
        filtradas.Should().OnlyContain(a => a.ClienteId == escenario.A.Id || a.ClienteId == escenario.B.Id || a.ClienteId == escenario.C.Id);
    }

    [Fact]
    public async Task Con_filtro_nunca_sale_una_alerta_sin_Cliente_empresarial()
    {
        var escenario = new Escenario();
        var clienteNoLeido = escenario.SembrarCentroDeEmpresaNoLeida();
        var handler = escenario.Alertas(escenario.Alcance(acotado: false));
        var todas = await handler.Handle(new ObtenerAlertasQuery(), CancellationToken.None);
        todas.Should().Contain(a => a.Estado == EstadoDocumento.Faltante && a.ClienteId == null,
            "sin filtro, la Faltante del Centro de una Empresa no leída sale sin Cliente empresarial");

        var filtradas = await handler.Handle(new ObtenerAlertasQuery([clienteNoLeido]), CancellationToken.None);

        filtradas.Should().BeEmpty("con filtro no se devuelve ninguna alerta sin Cliente empresarial");
    }
}
