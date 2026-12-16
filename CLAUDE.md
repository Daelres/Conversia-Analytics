# CLAUDE.md — Conversia

> Nombre de trabajo: **Conversia** (conversación + conversión). Provisional hasta validar marca y dominio.

## Qué es este proyecto

Plataforma SaaS para PyMEs que **captura y analiza las conversaciones comerciales de WhatsApp** entre asesores y clientes, y convierte esa información en métricas y tableros ejecutivos para tomar decisiones comerciales.

Los asesores **siguen respondiendo manualmente**; el sistema lee, clasifica, guarda y analiza los mensajes en segundo plano. No es (todavía) un chatbot que responda por los asesores.

Alianza: Daniel Escobar (arquitectura comercial y ventas, levanta las necesidades del cliente) + Daniel Restrepo (desarrollo de software y soluciones técnicas).

## Problema que resuelve

- Baja conversión en los embudos de venta sin saber por qué.
- Decisiones sin datos precisos; se culpa a los asesores sin evidencia.
- Alta rotación de personal comercial: el conocimiento se pierde con cada salida.

**Cliente piloto:** empresa de depilación láser con 4 sucursales que invierte en redes sociales pero no sabe por qué los clientes no cierran la compra.

## Principios de producto

1. **"Zapatero a tus zapatos":** resolver primero el problema concreto del cliente piloto, luego generalizar. No construir funciones "por si acaso".
2. **Dashboards ejecutivos simples:** un gerente debe entender la situación y "apagar un incendio" en segundos. Pocas métricas, claras y accionables. Si un reporte no se usa, sobra.
3. **No cargar a los asesores:** la captura de datos (edad, género, motivo de interés, origen, objeción) debe ser automática o casi automática.
4. **Confianza y cumplimiento primero:** privacidad, habeas data y políticas de WhatsApp no son opcionales.

## Alcance del MVP

1. **Ingesta:** recibir mensajes entrantes y salientes de WhatsApp vía webhook del proveedor y guardarlos.
2. **Modelo de datos:** empresas (multi-tenant), sucursales, asesores, contactos, conversaciones, mensajes, oportunidades y su estado en el embudo.
3. **Extracción y clasificación:** a partir de las conversaciones, identificar datos del cliente, motivo de interés, servicio consultado, objeciones y resultado (cerró / no cerró / en seguimiento).
4. **Métricas base:** tasa de conversión por sucursal, asesor y canal de origen; tiempo de primera respuesta; principales motivos de no cierre; volumen por día y hora.
5. **Dashboard ejecutivo:** una vista principal con 4–6 indicadores y alertas.

Fuera del MVP: respuestas automáticas del bot, conteo de personas o análisis de afluencia por cámara, integraciones con CRM/ERP externos.

## Stack

- **Backend:** .NET 10 (LTS), C#, ASP.NET Core Web API. La base del repo partió de una plantilla interna de DR, adaptada de SQL Server a PostgreSQL y ya reescrita para este producto (ver `docs/decisiones.md`).
- **Base de datos:** PostgreSQL (se descartó SQL Server por costos). ORM: EF Core con Npgsql.
- **WhatsApp:** 360dialog como proveedor de la API de WhatsApp Business (por validar). Ingesta por webhook y envío manual de texto con clave de API por canal cifrada (docs/MESSAGING.md); modo sandbox interno por empresa para pruebas sin 360dialog (docs/SANDBOX.md).
- **Infraestructura:** Azure.
- **Frontend del dashboard:** Blazor Web.
- **Análisis de texto / IA:** reglas en español (por defecto) y Claude Haiku 5.5 vía el SDK oficial de Anthropic (`Classification:Provider=Llm`), con seudonimización y preprocesamiento para ahorrar tokens; lee cada empresa según su horario (cada noche por defecto, configurable por el administrador; lotes de Message Batches), solo en Development hasta levantar la puerta del diseño llm-extraction (docs/CLASSIFICATION.md). El asistente de ventas usa el mismo modelo con `Assistant:Generator=Llm` (también solo en Development; docs/ASSISTANT.md).

## Arquitectura propuesta (inicial, abierta a cambios)

```
WhatsApp ─► 360dialog ─► Webhook (API .NET) ─► Cola / procesamiento en segundo plano
                                     │                     │
                                     ▼                     ▼
                               PostgreSQL ◄──── Extracción y clasificación
                                     │
                                     ▼
                           API de métricas ─► Dashboard ejecutivo
```

- El webhook debe responder rápido y delegar el procesamiento (no bloquear la recepción).
- Procesamiento idempotente: los proveedores pueden reenviar el mismo evento.
- Multi-tenant desde el inicio: todo registro pertenece a una empresa (`tenant_id`).

## Convenciones de código

- Código, nombres de clases, métodos y variables en **inglés**; comentarios y documentación de negocio pueden ir en español.
- Estructura sugerida: `src/` (proyectos de la solución), `tests/`, `docs/`.
- Separar dominio, aplicación, infraestructura y API (arquitectura limpia, sin sobreingeniería).
- Configuración y secretos por variables de entorno o Azure Key Vault. **Nunca** credenciales, tokens ni números reales en el repositorio.
- Migraciones de base de datos con EF Core, versionadas en el repo.
- Pruebas unitarias para la lógica de clasificación y métricas; pruebas de integración para el webhook.

## Privacidad, cumplimiento y riesgos

- **Ley 1581 de 2012 (habeas data, Colombia):** se tratan datos personales de clientes finales. Se requiere autorización, finalidad clara, política de tratamiento y mecanismos de consulta y supresión.
- Minimizar datos: guardar solo lo necesario para las métricas. Evaluar anonimizar o seudonimizar números telefónicos en la capa analítica.
- Cifrado en tránsito y en reposo. Control de acceso por empresa y rol.
- **Políticas de WhatsApp/Meta:** evitar prácticas que provoquen bloqueo de números. Validar con el proveedor cómo leer conversaciones atendidas manualmente sin romper las políticas (por ejemplo, si el número puede seguir usando la app de WhatsApp Business mientras se conecta a la API).

## Preguntas abiertas

- ¿Cómo se capturan los mensajes que los asesores envían desde su teléfono o WhatsApp Web? (define la viabilidad técnica de todo el producto).
- Tecnología del dashboard: hoy es Blazor Web; falta confirmar si basta para el dashboard ejecutivo (React, Power BI embebido, otra).
- Motor de clasificación: híbrido (modelo de IA con reglas como respaldo) implementado en Development; falta validarlo con la API real y datos del piloto, y completar el endurecimiento antes de producción.
- Nombre definitivo del producto.

## Cómo trabajar en este repo (instrucciones para Claude)

- Antes de implementar algo grande, propón un plan breve y espera confirmación.
- Iteraciones pequeñas: cada cambio debe compilar y pasar las pruebas.
- Si una decisión no está en este archivo, pregunta en vez de asumir; cuando se decida, propone actualizar este archivo o `docs/decisiones.md`.
- Prioriza siempre lo que necesita el cliente piloto para el MVP.
- Notas de reuniones, backlog y decisiones detalladas van en `docs/`, no aquí.

## Estructura actual del repo

```
Conversia.slnx
global.json, .editorconfig, .config/dotnet-tools.json   # dotnet-ef 10.0.11 como herramienta local
docker-compose.yml, docker-compose.simulator.yml, .env.example, .dockerignore
docker-compose.llm-dev.yml, docker-compose.llm-real.yml   # solo desarrollo: clasificador con IA sobre Replay (sin clave) o contra la API real (docs/DOCKER.md)
.github/workflows/tests.yml
README.md                    # README del proyecto (en inglés): qué es, arranque con Docker, configuración, API
docs/
  decisiones.md              # registro de decisiones del proyecto
  ARCHITECTURE.md, EXTENDING.md, WORKFLOW.md, ERRORS.md, USERS_TENANTS_PERMISSIONS.md   # arquitectura y guías técnicas del proyecto
  BILLING.md                 # cobro recurrente de la suscripción con Wompi (sin facturación electrónica): modelo, estados, calendario de cobranza, configuración, hechos verificados de Wompi con URLs, pendientes por verificar y runbook
  ASSISTANT.md               # asistente de ventas con IA (etapa 5a determinista y 5b con el modelo: guardia, respuesta estructurada, verificación de datos, costos y evaluación): máquina de estados por conversación, temporizador durable, traspaso, ajustes, base de conocimiento versionada, aviso de asistente virtual (pendiente legal), interruptores de emergencia, políticas de Meta, costos y runbook
  PLATFORM_ADMIN.md          # administrador de plataforma: aprobación de empresas, límites por empresa (líneas, IA, envíos), inventario de licencias de 360dialog, monitoreo sin contenido privado, API /api/admin, arranque, modelo de seguridad y runbook
  WEBHOOKS.md                # ingesta del webhook de 360dialog (endpoint, mapeo, reintentos, cierre de conversaciones, formato no verificado)
  MESSAGING.md               # envío manual de mensajes por 360dialog: endpoints, pantallas de la Web, clave de API por canal cifrada, errores y límites del sandbox; multimedia (almacén IMediaStore local cifrado o Azure Blob, descarga, entrega, adjuntos, retención), coexistencia e importación del historial
  CLASSIFICATION.md          # clasificador de conversaciones: reglas en español y proveedor LLM (Claude Haiku 5.5, solo Development por ahora; opciones, costos, fallos)
  REPORTS.md                 # informes automáticos para gerentes: definiciones, calendario, paquete de datos, verificación de cifras del texto de la IA, plantilla de respaldo, correo (SMTP con TLS, baja en un clic) y WhatsApp, privacidad, costos y runbook
  METRICS.md                 # definición exacta de cada métrica del tablero, alertas y configuración
  SANDBOX.md                 # modo sandbox interno por empresa: quién lo activa, qué se simula y qué es real, reglas de datos y métricas, límites
  SIMULATOR.md               # simulador de webhooks (solo desarrollo): uso, seguridad y cómo probar con el sandbox de 360dialog
  PRUEBAS_SANDBOX.md         # guía de la fase de pruebas con el sandbox de 360dialog (en español) y lista de aceptación
  AWS.md                     # despliegue en AWS (MVP en un servidor, plan gratuito): arquitectura, modelo de seguridad, primer despliegue, valores de Parameter Store, operación, respaldos y paso al plan de pago
  DOCKER.md                  # las tres imágenes (api, migrator, web): build, variables, health checks, multi-arch y prueba de humo
src/
  Conversia.Domain/          # sin dependencias
  Conversia.Application/     # referencia Domain
  Conversia.Infrastructure/  # referencia Application; EF Core + Npgsql, migraciones en Persistence/Migrations
  Conversia.API/             # controllers (incluye /api/admin, solo para el administrador de plataforma); referencia Application e Infrastructure
  Conversia.Web/             # Blazor Web; referencia Application y habla con la API por HTTP. `/panel` es el tablero ejecutivo (aterrizaje tras iniciar sesión); sus piezas viven en Components/Dashboard y Dashboard/; `/bandeja` es la bandeja de los asesores (conversaciones abiertas por prioridad, insignias de la ventana de 24 horas, filtros; la lista se actualiza sola consultando `/bandeja/lista` cada pocos segundos con `wwwroot/js/inbox.js`, Components/Inbox, docs/MESSAGING.md); `/conversaciones` y `/conversaciones/{id}` son el listado y el detalle de chats; el detalle muestra los archivos de los mensajes (`ChatMedia.razor`, servidos por `/conversaciones/{id}/adjuntos/{messageId}`), permite adjuntar una imagen o un documento (`AttachmentComposer.razor`, `/conversaciones/{id}/adjuntar`) y trae el redactor para enviar un mensaje de texto a mano y, pasadas 24 horas del último mensaje del cliente, el de plantillas (`TemplateComposer.razor`; Components/Conversations, `MessageComposer.razor`, docs/MESSAGING.md); `/organizacion/canales/{id}/plantillas` lista y sincroniza las plantillas de un número y `/organizacion/mensajeria` activa las confirmaciones de lectura; `/organizacion` administra sucursales, asesores y números (con el aviso de línea desconectada por coexistencia; `/organizacion/canales/{id}/historial` activa la importación del historial, solo la persona propietaria) (el secreto del webhook se muestra una sola vez, Components/Organization) y, por número, la clave de API de 360dialog para enviar: `/organizacion/canales/{id}/clave-api` la guarda o reemplaza (nunca se vuelve a mostrar) y `/organizacion/canales/{id}/quitar-clave` la quita; `/mensajes` y `/mensajes/eventos` muestran los mensajes que el servicio ha leído y las entregas del webhook para comprobar que llegan (Components/Messages, docs/WEBHOOKS.md); con el modo sandbox activo (docs/SANDBOX.md) todas las páginas muestran un aviso, `/conversaciones/simular` inicia una conversación simulada, el detalle de una conversación de prueba ofrece un segundo redactor «Escribir como el cliente» y `/organizacion/sandbox/eliminar-datos` borra los datos de prueba; `/organizacion/facturacion` muestra plan, próximo cobro, medio de pago, cobro pendiente (pagar ahora o enlace de pago para PSE) e historial, y `/organizacion/facturacion/medio-de-pago` agrega la tarjeta o Nequi tokenizando en el navegador con `wwwroot/js/billing.js` (docs/BILLING.md); `/informes` administra los informes automáticos para gerentes (definiciones, historial; `/informes/nuevo`, `/informes/definiciones/{id}` y su vista previa, `/informes/{id}` legible en el celular e imprimible, `/informes/whatsapp` para aceptar recibirlos por WhatsApp y `/informes/baja` para darse de baja del correo; Components/Reports, docs/REPORTS.md); `/organizacion/asistente` configura el asistente de IA (activación por la persona propietaria, líneas, comportamiento) y `/organizacion/asistente/conocimiento` su base de conocimiento por versiones; la bandeja y el detalle muestran su estado («Pendiente de revisión», tomar/devolver la conversación) (docs/ASSISTANT.md); `/cuenta-pendiente` es el aterrizaje de una empresa pendiente o suspendida; `/admin` es el área del administrador de plataforma (login, empresas, cupo de líneas, límites, IA, modo sandbox, licencias en `/admin/licencias`, monitoreo en `/admin/monitoreo`, interruptores y conteos del asistente en `/admin/asistente` y `/admin/empresas/{id}/asistente`, planes de facturación en `/admin/facturacion`, suscripción de cada empresa en `/admin/empresas/{id}/facturacion`, auditoría) con sesión y cookie propias, Components/Pages/Admin, docs/PLATFORM_ADMIN.md
deploy/aws/                  # despliegue en AWS en un solo servidor (docs/AWS.md): plantilla CloudFormation, compose de producción endurecido, Caddyfile y scripts/unidades del servidor; los valores del entorno (dominios incluidos) viven solo en Parameter Store
docker/healthcheck.sh        # sonda de salud de los contenedores (bash /dev/tcp; las imágenes no traen curl)
scripts/                     # docker-build.sh (construye las tres imágenes) y docker-smoke-test.sh (prueba de aceptación de las imágenes; corre en CI); aws/put-secrets.sh (carga los valores cifrados en Parameter Store) y aws/release.sh (construye para arm64, sube e instala una versión sin SSH)
tools/
  Conversia.AssistantEval/         # evaluación del asistente de ventas con IA: conjunto versionado de chats sintéticos (eval-set.v1.json) y su ejecutor sobre Replay o, con clave, la API real (docs/ASSISTANT.md, «Evaluation»)
  Conversia.WebhookSimulator/      # solo desarrollo: llena una API local con conversaciones de WhatsApp creíbles (docs/SIMULATOR.md); su proyecto de pruebas es Conversia.WebhookSimulator.UnitTests
tests/
  Conversia.Domain.UnitTests/, Conversia.Application.UnitTests/, Conversia.Infrastructure.UnitTests/   # xUnit
  Conversia.IntegrationTests/      # API contra PostgreSQL real (Testcontainers; requiere Docker)
  Conversia.Web.IntegrationTests/  # Web contra la API y PostgreSQL reales (Testcontainers)
```

Comandos habituales:

```bash
cp .env.example .env                      # completar POSTGRES_PASSWORD y JWT_SIGNING_KEY
docker compose up -d --build              # PostgreSQL + migraciones + API (5030) + Web (5112)
docker compose up -d postgres             # solo PostgreSQL, para desarrollar con dotnet run
dotnet tool restore                       # una vez: dotnet-ef
dotnet build
dotnet test                               # las pruebas de integración necesitan Docker
dotnet run --project src/Conversia.API    # OpenAPI en /openapi/v1.json (Development)
```
