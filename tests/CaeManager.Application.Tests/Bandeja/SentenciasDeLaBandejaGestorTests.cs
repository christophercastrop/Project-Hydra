using CaeManager.Application.Centros;
using CaeManager.Application.Centros.Queries.ObtenerDocumentacionBloqueantePendiente;
using CaeManager.Application.Common;
using CaeManager.Application.Comunicaciones;
using CaeManager.Application.Comunicaciones.Queries.ObtenerSugerenciasVisitaCorreoPendientes;
using CaeManager.Application.Documentos;
using CaeManager.Application.Documentos.Queries.ObtenerAcreditacionesPorProveedor;
using CaeManager.Application.Empresas;
using CaeManager.Application.Integraciones;
using CaeManager.Application.Proyectos;
using CaeManager.Application.Tests.Clientes;
using CaeManager.Application.Tests.Comunicaciones;
using CaeManager.Application.Tests.Documentos;
using CaeManager.Application.Tests.Gestiones;
using CaeManager.Application.Tests.Integraciones;
using CaeManager.Application.Tests.Plantillas;
using CaeManager.Application.Tests.Proyectos;
using CaeManager.Application.Tests.Reportes;
using CaeManager.Application.Tests.TiposDocumento;
using CaeManager.Application.TiposDocumento;
using CaeManager.Application.Trabajadores;
using CaeManager.Application.Visitas;
using CaeManager.Application.Visitas.Queries.ObtenerVisitas;
using CaeManager.Domain.Centros;
using CaeManager.Domain.Common;
using CaeManager.Domain.Comunicaciones;
using CaeManager.Domain.Configuracion;
using CaeManager.Domain.Documentos;
using CaeManager.Domain.Empresas;
using CaeManager.Domain.Integraciones;
using CaeManager.Domain.Proyectos;
using CaeManager.Domain.Trabajadores;
using CaeManager.Domain.Visitas;
using FluentAssertions;
using Xunit;

namespace CaeManager.Application.Tests.Bandeja;

/// <summary>
/// R-09: idas a la base de datos de las Queries que compone <c>ObtenerBandejaGestorQuery</c>, con el mismo resultado. Cada ida
/// asíncrona sobre un conjunto contado es una sentencia SQL (<see cref="ContadorDeIdas"/>); un join no cuenta aparte, igual que
/// en EF. Solo cuentan los conjuntos contados: el alcance, la evaluación de acceso, ParametrosSistema y los conjuntos auxiliares
/// de Visitas (VisitasTrabajadores, Documentos, TiposDocumento) van por falsos que no cuentan, así que las cifras son las idas de
/// esos conjuntos, no el total de sentencias de cada Query. Casos: Gestor CAE con Asignación de Cartera (y una fila fuera de ella, que no sale), Gestor CAE fuera de la cartera, y
/// un Centro de otro Tenant o cuyo Cliente empresarial no se ve (en memoria no hay filtro de Tenant ni RLS: se representa su
/// resultado, una fila que el conjunto no devuelve).
/// </summary>
public class SentenciasDeLaBandejaGestorTests
{
    private readonly ContadorDeIdas _idas = new();
    private readonly EmpresasContadas _empresas;
    private readonly CentrosContados _centros;
    private readonly Empresa _clienteVisible = new("Cliente visible, S.A.");
    private readonly Empresa _empresaPropietaria = new("Propietaria, S.L.");
    private readonly Centro _enCartera;
    private readonly Centro _fueraDeCartera;
    private readonly Centro _conClienteOculto;
    private readonly Centro _deOtroTenant;

    public SentenciasDeLaBandejaGestorTests()
    {
        _empresas = new EmpresasContadas(_idas);
        _centros = new CentrosContados(_idas);
        _enCartera = new Centro(_clienteVisible.Id, _empresaPropietaria.Id, "Centro en cartera");
        _fueraDeCartera = new Centro(_clienteVisible.Id, _empresaPropietaria.Id, "Centro fuera de cartera");
        // Su Cliente empresarial es una Empresa que el filtro de Tenant no devuelve.
        _conClienteOculto = new Centro(Guid.NewGuid(), _empresaPropietaria.Id, "Centro con Cliente oculto");
        // El conjunto de Centros no lo devuelve: es de otro Tenant.
        _deOtroTenant = new Centro(_clienteVisible.Id, _empresaPropietaria.Id, "Centro de otro Tenant");
        _empresas.ListaEmpresas.AddRange([_clienteVisible, _empresaPropietaria]);
        _centros.ListaCentros.AddRange([_enCartera, _fueraDeCartera, _conClienteOculto]);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(8)]
    public async Task Sugerencias_del_Gestor_CAE_con_cartera_en_tres_idas_con_nombre_y_Cliente(int conversacionesAdicionales)
    {
        var s = new EscenarioSugerencias(this);
        var adicionales = Enumerable.Range(0, conversacionesAdicionales)
            .Select(_ => s.Sembrar(_enCartera.Id)).ToList();

        var resultado = await s.Handler(new AlcanceDatosServiceFalso(tieneAccesoTotal: false,
            clienteIdsVisibles: [_clienteVisible.Id],
            centroIdsVisibles: [_enCartera.Id, _conClienteOculto.Id])).Handle(new(), CancellationToken.None);

        var esperadas = new[]
        {
            s.Esperada(s.EnCartera, _enCartera, _clienteVisible),
            s.Esperada(s.ConClienteOculto, _conClienteOculto, cliente: null),
        }.Concat(adicionales.Select(sugerencia => s.Esperada(sugerencia, _enCartera, _clienteVisible)));
        resultado.Should().BeEquivalentTo(esperadas);
        // Una ida para las conexiones, una para las sugerencias y una para enriquecer sus Centros.
        _idas.Idas.Should().Be(3);
    }

    [Fact]
    public async Task Sugerencia_de_un_Centro_de_otro_Tenant_sin_nombre_ni_Cliente()
    {
        var s = new EscenarioSugerencias(this);

        var resultado = await s.Handler(new AlcanceDatosServiceFalso()).Handle(new(), CancellationToken.None);

        resultado.Should().BeEquivalentTo(new[]
        {
            s.Esperada(s.EnCartera, _enCartera, _clienteVisible),
            s.Esperada(s.FueraDeCartera, _fueraDeCartera, _clienteVisible),
            s.Esperada(s.ConClienteOculto, _conClienteOculto, cliente: null),
            s.Esperada(s.DeOtroTenant, centro: null, cliente: null),
            s.Esperada(s.SinCentro, centro: null, cliente: null),
        });
        _idas.Idas.Should().Be(3);
    }

    private sealed class EscenarioSugerencias
    {
        private readonly SentenciasDeLaBandejaGestorTests _t;
        private readonly SugerenciasContadas _comunicaciones;
        private readonly ConexionesContadas _integraciones;

        public EscenarioSugerencias(SentenciasDeLaBandejaGestorTests t)
        {
            _t = t;
            _comunicaciones = new SugerenciasContadas(t._idas);
            _integraciones = new ConexionesContadas(t._idas);
            EnCartera = Sembrar(t._enCartera.Id);
            FueraDeCartera = Sembrar(t._fueraDeCartera.Id);
            ConClienteOculto = Sembrar(t._conClienteOculto.Id);
            DeOtroTenant = Sembrar(t._deOtroTenant.Id);
            SinCentro = Sembrar(null);
        }

        public SugerenciaVisitaCorreo EnCartera { get; }
        public SugerenciaVisitaCorreo FueraDeCartera { get; }
        public SugerenciaVisitaCorreo ConClienteOculto { get; }
        public SugerenciaVisitaCorreo DeOtroTenant { get; }
        public SugerenciaVisitaCorreo SinCentro { get; }

        public SugerenciaVisitaCorreo Sembrar(Guid? centroId)
        {
            var conexion = new ConexionIntegracion($"obra-{_integraciones.ConexionesLista.Count}@ejemplo.test", "Buzón compartido");
            var conversacion = new Conversacion("Pide visita el lunes", clienteId: _t._clienteVisible.Id);
            conversacion.AsociarConexion(conexion.Id, "pide-visita");
            var mensaje = conversacion.AgregarMensaje(DireccionMensaje.Entrante, CanalConversacion.Correo, "obra@contraparte.es", "<p>El lunes.</p>");
            var sugerencia = new SugerenciaVisitaCorreo(mensaje.Id, centroId, DiaDeNegocio.Hoy().AddDays(1), null, "Pide visita", 90, 90, 90);
            _integraciones.ConexionesLista.Add(conexion);
            _comunicaciones.ListaConversaciones.Add(conversacion);
            _comunicaciones.ListaMensajes.Add(mensaje);
            _comunicaciones.ListaSugerenciasVisitaCorreo.Add(sugerencia);
            return sugerencia;
        }

        public ObtenerSugerenciasVisitaCorreoPendientesQueryHandler Handler(AlcanceDatosServiceFalso alcance) =>
            new(_comunicaciones, _t._centros, _t._empresas, _integraciones, alcance,
                new CurrentUserServiceFalso(Guid.NewGuid(), "GestorCae"), new TenantActualDeSugerencias(Guid.NewGuid()));

        public SugerenciaVisitaCorreoPendienteDto Esperada(SugerenciaVisitaCorreo s, Centro? centro, Empresa? cliente) => new(
            s.Id, s.CentroId, centro?.Nombre, s.FechaInicioSugerida, s.Resumen, CanalConversacion.Correo, s.CreadaEnUtc,
            ClienteId: cliente?.Id, ClienteNombre: cliente?.RazonSocial);
    }

    private sealed record TenantActualDeSugerencias(Guid? TenantId) : ITenantActual;

    /// <summary>El bloqueo en el Centro de otro Tenant no sale: el conjunto de Centros no lo devuelve.</summary>
    [Fact]
    public async Task Bloqueos_del_Gestor_CAE_con_cartera_en_tres_idas_con_el_mismo_resultado()
    {
        var b = new EscenarioBloqueos(this);

        var resultado = await b.Handler(b.EvaluacionDeLaCartera()).Handle(new(), CancellationToken.None);

        resultado.Should().BeEquivalentTo(new[]
        {
            b.Esperado(_conClienteOculto, b.Bea, cliente: null),
            b.Esperado(_enCartera, b.Ana, _clienteVisible),
        }, o => o.WithStrictOrdering());
        // Nombre y Cliente de los Centros en una sola ida, nombres de los Tipos y nombres de las Empresas. Sin voluntarios entre
        // los bloqueados no se pregunta por los inactivos.
        _idas.Idas.Should().Be(3);
    }

    [Fact]
    public async Task Bloqueos_del_Gestor_CAE_fuera_de_cartera_sin_ninguna_ida()
    {
        var b = new EscenarioBloqueos(this);

        var resultado = await b.Handler(EvaluacionDeAccesoPorCentro.Vacia).Handle(new(), CancellationToken.None);

        resultado.Should().BeEmpty();
        _idas.Idas.Should().Be(0);
    }

    /// <summary>El voluntario sin actividad en curso está inactivo: no tiene bloqueos que resolver.</summary>
    [Fact]
    public async Task Bloqueos_del_Gestor_CAE_sin_los_voluntarios_inactivos()
    {
        var b = new EscenarioBloqueos(this);
        var voluntario = Trabajador.DeEmpresa(_empresaPropietaria.Id, "Vera", "Vidal", "00000000T");
        voluntario.CambiarTipoContratacion(TipoContratacion.Voluntario);
        b.Trabajadores.ListaTrabajadores.Add(voluntario);
        var vera = b.Ana with { TrabajadorId = voluntario.Id, TrabajadorNombre = "Vera Vidal", EsVoluntario = true };
        // Control: un voluntario con un Evento sin terminar está activo y sí tiene su bloqueo.
        var activo = Trabajador.DeEmpresa(_empresaPropietaria.Id, "Vito", "Vega", "00000001R");
        activo.CambiarTipoContratacion(TipoContratacion.Voluntario);
        b.Trabajadores.ListaTrabajadores.Add(activo);
        var hoy = DiaDeNegocio.Hoy();
        var evento = Proyecto.Crear(Guid.NewGuid(), _enCartera.Id, "Evento Demo", hoy.AddDays(-1), hoy.AddDays(30), null, TipoProyecto.Evento);
        b.Proyectos.ListaProyectos.Add(evento);
        b.Proyectos.ListaProyectosTecnicos.Add(new ProyectoTecnico(evento.Id, activo.Id, hoy.AddDays(-1)));
        var vito = b.Ana with { TrabajadorId = activo.Id, TrabajadorNombre = "Vito Vega", EsVoluntario = true };
        var evaluacion = new EvaluacionDeAccesoPorCentro([b.Ana, vera, vito],
            [b.Requisito(b.Ana, SituacionDeRequisitoBloqueante.Ausente), b.Requisito(vera, SituacionDeRequisitoBloqueante.Ausente),
             b.Requisito(vito, SituacionDeRequisitoBloqueante.Ausente)]);

        var resultado = await b.Handler(evaluacion).Handle(new(), CancellationToken.None);

        resultado.Select(d => d.TrabajadorId).Should().BeEquivalentTo([b.Ana.TrabajadorId, activo.Id]);
    }

    private sealed class EscenarioBloqueos
    {
        private readonly SentenciasDeLaBandejaGestorTests _t;
        private readonly TiposContados _tipos;

        public EscenarioBloqueos(SentenciasDeLaBandejaGestorTests t)
        {
            _t = t;
            _tipos = new TiposContados(t._idas);
            _tipos.ListaTiposDocumento.Add(Tipo);
            Trabajadores = new TrabajadoresContados(t._idas);
            Ana = new AsignacionEvaluada(t._enCartera.Id, Guid.NewGuid(), "Ana Alba", t._empresaPropietaria.Id, t._empresaPropietaria.Id, EsVoluntario: false);
            Bea = new AsignacionEvaluada(t._conClienteOculto.Id, Guid.NewGuid(), "Bea Bueno", t._empresaPropietaria.Id, t._empresaPropietaria.Id, EsVoluntario: false);
            Carla = new AsignacionEvaluada(t._deOtroTenant.Id, Guid.NewGuid(), "Carla Cano", t._empresaPropietaria.Id, t._empresaPropietaria.Id, EsVoluntario: false);
        }

        public TipoDocumento Tipo { get; } = new("Formación", null, false, 0, AmbitoAplicacion.Trabajador, RequisitoDocumental.Si);
        public AsignacionEvaluada Ana { get; }
        public AsignacionEvaluada Bea { get; }
        public AsignacionEvaluada Carla { get; }
        public TrabajadoresContados Trabajadores { get; }
        public ProyectosQueryContextFalso Proyectos { get; } = new();

        public RequisitoEvaluado Requisito(AsignacionEvaluada a, SituacionDeRequisitoBloqueante situacion) =>
            new(a.CentroId, a.TrabajadorId, Tipo.Id, AmbitoAplicacion.Trabajador, null, new ResultadoDeRequisito(situacion, null, null), 0);

        public EvaluacionDeAccesoPorCentro EvaluacionDeLaCartera() => new(
            [Ana, Bea, Carla],
            [Requisito(Ana, SituacionDeRequisitoBloqueante.Ausente), Requisito(Bea, SituacionDeRequisitoBloqueante.Ausente),
             Requisito(Ana, SituacionDeRequisitoBloqueante.Cumplido), Requisito(Carla, SituacionDeRequisitoBloqueante.Ausente)]);

        public ObtenerDocumentacionBloqueantePendienteQueryHandler Handler(EvaluacionDeAccesoPorCentro evaluacion) =>
            new(_t._centros, _tipos, _t._empresas, new VoluntariosInactivos(Trabajadores, Proyectos), new EvaluacionFija(evaluacion));

        public DocumentacionBloqueantePendienteDto Esperado(Centro centro, AsignacionEvaluada a, Empresa? cliente) => new(
            centro.Id, centro.Nombre, a.TrabajadorId, a.TrabajadorNombre, Tipo.Id, Tipo.Nombre,
            ClienteId: cliente?.Id, ClienteNombre: cliente?.RazonSocial,
            EmpresaId: _t._empresaPropietaria.Id, EmpresaNombre: _t._empresaPropietaria.RazonSocial,
            Ambito: AmbitoAplicacion.Trabajador, Situacion: SituacionDeRequisitoBloqueante.Ausente);
    }

    private sealed class EvaluacionFija(EvaluacionDeAccesoPorCentro evaluacion) : IEvaluacionDeAccesoPorCentroService
    {
        public Task<EvaluacionDeAccesoPorCentro> EvaluarAsync(IReadOnlyCollection<Guid>? centroIds, CancellationToken cancellationToken) =>
            Task.FromResult(evaluacion);

        public Task<EvaluacionDeAccesoPorCentro> EvaluarTrabajadorAsync(
            Guid trabajadorId, IReadOnlyCollection<Guid> centroIds, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("La bandeja requiere la evaluación de todos los Trabajadores visibles.");
    }

    [Theory]
    [InlineData(1, 1)]
    [InlineData(201, 2)]
    public async Task Visitas_urgentes_del_Gestor_CAE_con_cartera_una_ida_de_Visitas_por_pagina_sin_count(int urgentes, int paginas)
    {
        var v = new EscenarioVisitas(this);
        var enCartera = Enumerable.Range(0, urgentes).Select(_ => v.AnadirUrgente(_enCartera)).ToList();
        v.AnadirUrgente(_fueraDeCartera);

        var resultado = await v.Handler(new AlcanceDatosServiceFalso(tieneAccesoTotal: false, centroIdsVisibles: [_enCartera.Id]))
            .Handle(new ObtenerVisitasUrgentesQuery(), CancellationToken.None);

        resultado.Select(x => (x.Id, x.CentroId, x.ClienteId)).Should()
            .BeEquivalentTo(enCartera.Select(x => (x.Id, _enCartera.Id, _clienteVisible.Id)));
        // La página de cada vuelta del recorrido por clave; su total no lo lee nadie.
        _idas.Idas.Should().Be(paginas);
    }

    /// <summary>Solo el recorrido por clave deja de contar: el listado paginado sigue leyendo su total.</summary>
    [Fact]
    public async Task El_listado_paginado_de_Visitas_sigue_contando_su_total()
    {
        var v = new EscenarioVisitas(this);
        v.AnadirUrgente(_enCartera);
        v.AnadirUrgente(_enCartera);

        var resultado = await v.Handler(new AlcanceDatosServiceFalso())
            .Handle(new ObtenerVisitasQuery(null, false, null, TamanoPagina: 1), CancellationToken.None);

        resultado.TotalElementos.Should().Be(2);
        _idas.Idas.Should().Be(2, "el count(*) y la página");
    }

    private sealed class EscenarioVisitas(SentenciasDeLaBandejaGestorTests t)
    {
        private readonly List<Visita> _visitas = [];
        private readonly ConfiguracionQueryContextFalso _configuracion = new() { ListaParametrosSistema = { new ParametroSistema(30, 7) } };

        public Visita AnadirUrgente(Centro centro)
        {
            var manana = DiaDeNegocio.Hoy().AddDays(1);
            var visita = new Visita(centro.Id, manana, manana, null);
            _visitas.Add(visita);
            return visita;
        }

        public ObtenerVisitasQueryHandler Handler(AlcanceDatosServiceFalso alcance) =>
            new(t._centros, _configuracion, new DocumentosQueryContextFalso(), t._empresas, new TiposDocumentoQueryContextFalso(),
                new VisitasContadas(_visitas, t._idas), alcance, new TrabajadoresQueryContextFalso());
    }

    /// <summary>La acreditación del Centro de otro Tenant no sale: el conjunto de Centros no lo devuelve.</summary>
    [Fact]
    public async Task Pendientes_en_plataforma_del_Gestor_CAE_con_cartera_con_una_sola_lectura_de_Empresas()
    {
        var p = new EscenarioPlataformas(this);
        p.Sembrar(_deOtroTenant, Documento.DeEmpresa(_empresaPropietaria.Id, p.TipoEmpresa.Id, new DateOnly(2026, 1, 1), VigenciaDocumento.NoCaduca));

        var resultado = await p.Handler(new AlcanceDatosServiceFalso(tieneAccesoTotal: false,
            centroIdsParaGestion: [_enCartera.Id, _conClienteOculto.Id, _deOtroTenant.Id],
            empresaIdsParaGestion: [_empresaPropietaria.Id])).Handle(new(), CancellationToken.None);

        Filas(resultado).Should().BeEquivalentTo(new[]
        {
            (_clienteVisible.Id, _clienteVisible.RazonSocial, p.DeEmpresa.Id, _empresaPropietaria.RazonSocial, EstadoAcreditacion.Rechazada, (string?)EscenarioPlataformas.Motivo),
            (_clienteVisible.Id, _clienteVisible.RazonSocial, p.DeTrabajador.Id, "Ana Alba", EstadoAcreditacion.PendienteDeSubir, (string?)null),
            (_conClienteOculto.ClienteId, "—", p.ConClienteOculto.Id, _empresaPropietaria.RazonSocial, EstadoAcreditacion.PendienteDeSubir, (string?)null),
        });
        // Filas, Proveedores, Empresas (Clientes y propietarias a la vez), Trabajadores e historial de rechazos.
        _idas.Idas.Should().Be(5);
    }

    [Fact]
    public async Task Pendientes_en_plataforma_sin_Trabajadores_no_los_lee()
    {
        var p = new EscenarioPlataformas(this);

        var resultado = await p.Handler(new AlcanceDatosServiceFalso(tieneAccesoTotal: false,
            centroIdsParaGestion: [_conClienteOculto.Id], empresaIdsParaGestion: [_empresaPropietaria.Id])).Handle(new(), CancellationToken.None);

        Filas(resultado).Should().BeEquivalentTo(new[]
        {
            (_conClienteOculto.ClienteId, "—", p.ConClienteOculto.Id, _empresaPropietaria.RazonSocial, EstadoAcreditacion.PendienteDeSubir, (string?)null),
        });
        // Filas, Proveedores, Empresas e historial de rechazos.
        _idas.Idas.Should().Be(4);
    }

    private static IEnumerable<(Guid ClienteId, string ClienteNombre, Guid AcreditacionId, string PropietarioNombre, EstadoAcreditacion Estado, string? Motivo)>
        Filas(IReadOnlyList<ProveedorAcreditacionesDto> resultado) =>
        resultado.SelectMany(p => p.Clientes.SelectMany(c => c.Documentos.Select(d =>
            (c.ClienteId, c.ClienteNombre, d.AcreditacionId, d.PropietarioNombre, d.Estado, d.UltimoMotivoRechazo))));

    private sealed class EscenarioPlataformas
    {
        public const string Motivo = "Falta la firma del responsable";

        private readonly SentenciasDeLaBandejaGestorTests _t;
        private readonly DocumentosContados _documentos;
        private readonly ProveedoresContados _proveedores;
        private readonly TrabajadoresContados _trabajadores;
        private readonly TiposDocumentoQueryContextFalso _tipos = new();
        private readonly ProveedorPlataformaCae _proveedor = new("dokify", "Dokify");

        public EscenarioPlataformas(SentenciasDeLaBandejaGestorTests t)
        {
            _t = t;
            _documentos = new DocumentosContados(t._idas);
            _proveedores = new ProveedoresContados(t._idas);
            _trabajadores = new TrabajadoresContados(t._idas);
            _proveedores.ListaProveedores.Add(_proveedor);
            _tipos.ListaTiposDocumento.AddRange([TipoEmpresa, TipoTrabajador]);
            var ana = Trabajador.DeSubcontrata(Guid.NewGuid(), "Ana", "Alba", "60005301A");
            _trabajadores.ListaTrabajadores.Add(ana);

            DeEmpresa = Sembrar(t._enCartera, Documento.DeEmpresa(t._empresaPropietaria.Id, TipoEmpresa.Id, new DateOnly(2026, 1, 1), VigenciaDocumento.NoCaduca));
            DeEmpresa.CambiarEstadoAMano(EstadoAcreditacion.Rechazada, new DateOnly(2026, 11, 10), Motivo, "Nota interna",
                Guid.NewGuid(), DateTime.UtcNow.AddMinutes(-10));
            _documentos.ListaRechazosAcreditacionDocumentoPlataforma.AddRange(DeEmpresa.HistorialRechazos);
            DeTrabajador = Sembrar(t._enCartera, Documento.DeTrabajador(ana.Id, TipoTrabajador.Id, new DateOnly(2026, 1, 1), VigenciaDocumento.NoCaduca));
            ConClienteOculto = Sembrar(t._conClienteOculto, Documento.DeEmpresa(t._empresaPropietaria.Id, TipoEmpresa.Id, new DateOnly(2026, 1, 1), VigenciaDocumento.NoCaduca));
        }

        public TipoDocumento TipoEmpresa { get; } = new("Certificado", null, false, 1, AmbitoAplicacion.Empresa, RequisitoDocumental.Si);
        public TipoDocumento TipoTrabajador { get; } = new("Formación", null, false, 0, AmbitoAplicacion.Trabajador, RequisitoDocumental.Si);
        public AcreditacionDocumentoPlataforma DeEmpresa { get; }
        public AcreditacionDocumentoPlataforma DeTrabajador { get; }
        public AcreditacionDocumentoPlataforma ConClienteOculto { get; }

        public AcreditacionDocumentoPlataforma Sembrar(Centro centro, Documento documento)
        {
            var canal = CanalGestionDocumental.DePlataforma(centro.Id, "Portal", _proveedor.Id, "https://portal.ejemplo.test", null, null);
            var acreditacion = new AcreditacionDocumentoPlataforma(documento.Id, canal.Id);
            _documentos.ListaDocumentos.Add(documento);
            _documentos.ListaAcreditacionesDocumentoPlataforma.Add(acreditacion);
            _t._centros.ListaCanalesGestionDocumental.Add(canal);
            return acreditacion;
        }

        public ObtenerAcreditacionesPorProveedorQueryHandler Handler(AlcanceDatosServiceFalso alcance) => new(
            _documentos, _t._centros, _proveedores, _trabajadores, _t._empresas, _tipos, alcance,
            new CurrentUserServiceFalso(Guid.NewGuid(), "GestorCae"));
    }

    private sealed class CentrosContados(ContadorDeIdas idas) : CentrosQueryContextFalso, ICentrosQueryContext
    {
        IQueryable<Centro> ICentrosQueryContext.Centros => new QueryableContado<Centro>(ListaCentros.AsQueryable(), idas);
    }

    private sealed class EmpresasContadas(ContadorDeIdas idas) : EmpresasQueryContextFalso, IEmpresasQueryContext
    {
        IQueryable<Empresa> IEmpresasQueryContext.Empresas => new QueryableContado<Empresa>(ListaEmpresas.AsQueryable(), idas);
    }

    private sealed class TiposContados(ContadorDeIdas idas) : TiposDocumentoQueryContextFalso, ITiposDocumentoQueryContext
    {
        IQueryable<TipoDocumento> ITiposDocumentoQueryContext.TiposDocumento =>
            new QueryableContado<TipoDocumento>(ListaTiposDocumento.AsQueryable(), idas);
    }

    private sealed class SugerenciasContadas(ContadorDeIdas idas) : ComunicacionesQueryContextFalso, IComunicacionesQueryContext
    {
        IQueryable<SugerenciaVisitaCorreo> IComunicacionesQueryContext.SugerenciasVisitaCorreo =>
            new QueryableContado<SugerenciaVisitaCorreo>(ListaSugerenciasVisitaCorreo.AsQueryable(), idas);
    }

    private sealed class ConexionesContadas(ContadorDeIdas idas) : IntegracionesQueryContextFalso, IIntegracionesQueryContext
    {
        IQueryable<ConexionIntegracion> IIntegracionesQueryContext.ConexionesIntegracion =>
            new QueryableContado<ConexionIntegracion>(ConexionesLista.AsQueryable(), idas);
    }

    private sealed class DocumentosContados(ContadorDeIdas idas) : DocumentosQueryContextFalso, IDocumentosQueryContext
    {
        IQueryable<AcreditacionDocumentoPlataforma> IDocumentosQueryContext.AcreditacionesDocumentoPlataforma =>
            new QueryableContado<AcreditacionDocumentoPlataforma>(ListaAcreditacionesDocumentoPlataforma.AsQueryable(), idas);

        IQueryable<RechazoAcreditacionDocumentoPlataforma> IDocumentosQueryContext.RechazosAcreditacionDocumentoPlataforma =>
            new QueryableContado<RechazoAcreditacionDocumentoPlataforma>(ListaRechazosAcreditacionDocumentoPlataforma.AsQueryable(), idas);
    }

    private sealed class ProveedoresContados(ContadorDeIdas idas) : ProveedoresPlataformaCaeQueryContextFalso, IProveedoresPlataformaCaeQueryContext
    {
        IQueryable<ProveedorPlataformaCae> IProveedoresPlataformaCaeQueryContext.ProveedoresPlataformaCae =>
            new QueryableContado<ProveedorPlataformaCae>(ListaProveedores.AsQueryable(), idas);
    }

    private sealed class TrabajadoresContados(ContadorDeIdas idas) : TrabajadoresQueryContextFalso, ITrabajadoresQueryContext
    {
        IQueryable<Trabajador> ITrabajadoresQueryContext.Trabajadores => new QueryableContado<Trabajador>(ListaTrabajadores.AsQueryable(), idas);
    }

    private sealed class VisitasContadas(List<Visita> visitas, ContadorDeIdas idas) : IVisitasQueryContext
    {
        public IQueryable<Visita> Visitas => new QueryableContado<Visita>(visitas.AsQueryable(), idas);

        public IQueryable<VisitaTrabajador> VisitasTrabajadores =>
            new TestAsyncQueryable<VisitaTrabajador>(Array.Empty<VisitaTrabajador>().AsQueryable());
    }
}
