
import { defineConfig, type DefaultTheme, type UserConfig } from "vitepress"
import { withMermaid } from "vitepress-plugin-mermaid"
import llmstxt from 'vitepress-plugin-llms'
import blockEmbedPlugin from 'markdown-it-block-embed'
import { execFileSync } from 'node:child_process'
import { rmSync } from 'node:fs'
import { dirname, resolve } from 'node:path'
import { fileURLToPath } from 'node:url'

const docsRoot = resolve(dirname(fileURLToPath(import.meta.url)), '..')
const freightShippingSamplePath = resolve(docsRoot, 'src/samples/FreightShipping')
const freightShippingZipPath = resolve(docsRoot, 'public/freight-shipping-tutorial.zip')

function freightShippingTutorialZipPlugin() {
  return {
    name: 'freight-shipping-tutorial-zip',
    apply: 'build',
    buildStart() {
      console.info(`[freight-shipping-tutorial-zip] Building zip from ${freightShippingSamplePath}`)
      rmSync(freightShippingZipPath, { force: true })
      execFileSync('zip', ['-r', '-q', freightShippingZipPath, '.', '-x', 'bin/*', 'obj/*'], {
        cwd: freightShippingSamplePath
      })
      console.info(`[freight-shipping-tutorial-zip] Wrote ${freightShippingZipPath}`)
    }
  }
}

const config: UserConfig<DefaultTheme.Config> = {
  base: '/',
  lang: 'en-US',
  title: 'Marten',
  titleTemplate: ':title | Marten - .NET Document DB & Event Store',
  description: '.NET Transactional Document DB and Event Store on PostgreSQL',
  head: [
    ['link', { rel: 'apple-touch-icon', type: 'image/png', size: "180x180", href: '/apple-touch-icon.png' }],
    ['link', { rel: 'icon', type: 'image/png', size: "32x32", href: '/favicon-32x32.png' }],
    ['link', { rel: 'icon', type: 'image/png', size: "16x16", href: '/favicon-16x16.png' }],
    ['link', { rel: 'manifest', manifest: '/manifest.json' }],
    ['meta', { property: 'og:title', content: 'Marten' }],
    ['meta', { property: 'og:type', content: 'website' }],
    ['meta', { property: 'og:description', content: '.NET Transactional Document DB and Event Store on PostgreSQL' }],
    ['meta', { property: 'og:image', content: 'https://martendb.io/social.png' }],
    ['meta', { property: 'og:url', content: 'https://martendb.io' }],
    ['meta', { property: 'twitter:card', content: 'summary_large_image' }],
    ['meta', { property: 'twitter:site', content: 'marten_lib' }],
    ['meta', { property: 'twitter:creator', content: 'marten_lib' }],
    ['meta', { property: 'twitter:image', content: 'https://martendb.io/social.png' }],
    // JSON-LD structured data for search engines
    ['script', { type: 'application/ld+json' }, JSON.stringify({
      '@context': 'https://schema.org',
      '@type': 'SoftwareSourceCode',
      'name': 'Marten',
      'description': '.NET Transactional Document DB and Event Store on PostgreSQL',
      'url': 'https://martendb.io',
      'codeRepository': 'https://github.com/JasperFx/marten',
      'programmingLanguage': 'C#',
      'runtimePlatform': '.NET',
      'license': 'https://opensource.org/licenses/MIT',
      'author': {
        '@type': 'Organization',
        'name': 'JasperFx Software',
        'url': 'https://www.jasperfx.net'
      }
    })]
  ],

  sitemap: {
    hostname: 'https://martendb.io'
  },

  lastUpdated: true,

  themeConfig: {
    logo: '/logo.png',

    nav: [
      {
        text: 'latest (v10.x)',
        items: [
          { text: 'v7.x', link: 'https://marten-docs-v7.netlify.app', target: "_blank" },
          { text: 'v6.x', link: 'https://marten-docs-v6.netlify.app', target: "_blank" },
          { text: 'v5.x', link: 'https://marten-docs-v5.netlify.app', target: "_blank" },
          { text: 'v4.x', link: 'https://marten-docs-v4.netlify.app', target: "_blank" },
          { text: 'v3.x', link: 'https://martendb.io/v3/index.html', target: "_blank" }
        ]
      },
      { text: 'Intro', link: '/introduction' },
      { text: 'Document DB', link: '/documents/', activeMatch: '/documents/' },
      { text: 'Event Store', link: '/events/', activeMatch: '/events/' },
      { text: 'Tutorials', link: '/tutorials/', activeMatch: '/tutorials/' },
      { text: 'Migration', link: '/migration-guide' },
      { text: 'Support Plans', link: 'https://www.jasperfx.net/support-plans/' },
      { text: 'Join Chat', link: 'https://discord.gg/WMxrvegf8H' },
      { text: 'LLM Friendly Docs', link: 'https://martendb.io/llms-full.txt' },
    ],

    // algolia: {
    //   appId: '9S7KY0SIDO',
    //   apiKey: '5b95a0e704fcf10d97ae621741cd907d',
    //   indexName: 'marten_index'
    // },
    search: {
      provider: 'local'
    },

    editLink: {
      pattern: 'https://github.com/JasperFx/marten/edit/master/docs/:path',
      text: 'Suggest changes to this page'
    },

    socialLinks: [
      { icon: 'twitter', link: 'https://twitter.com/intent/follow?original_referer=https%3A%2F%2Fmartendb.io%2F&ref_src=twsrc%5Etfw&region=follow_link&screen_name=marten_lib&tw_p=followbutton' },
      { icon: 'github', link: 'https://github.com/JasperFx/marten' },
    ],

    footer: {
      message: 'Released under the MIT License.',
      copyright: 'Copyright © Jeremy D. Miller, Babu Annamalai, Oskar Dudycz, Joona-Pekka Kokko and contributors.',
    },

    sidebar: {
      '/': [
        {
          text: 'Introduction',
          collapsed: true,
          items: [
            { text: 'What is Marten?', link: '/introduction' },
            { text: 'Getting Started', link: '/getting-started' },
            { text: 'Support Policy', link: '/support-policy' },
          ]
        },
        {
          text: 'Configuration',
          collapsed: true,
          items: [
            { text: 'Bootstrapping Marten', link: '/configuration/hostbuilder' },
            { text: 'Azure PostgreSQL with Entra ID', link: '/configuration/azure-managed-identity' },
            { text: 'Composite Configuration Across Assemblies', link: '/configuration/composite-configuration' },
            { text: 'Configuring Document Storage', link: '/configuration/storeoptions' },
            { text: 'Json Serialization', link: '/configuration/json' },
            { text: 'Resiliency Policies', link: '/configuration/retries' },
            { text: 'Command Line Tooling', link: '/configuration/cli' },
            { text: 'JasperFx Commands in the Aspire Dashboard', link: '/configuration/aspire-commands' },
            { text: 'Optimized Development Workflow', link: '/configuration/optimized_artifact_workflow' },
            { text: 'Publishing with Native AOT', link: '/configuration/aot-publishing' },
            { text: 'Environment Checks', link: '/configuration/environment-checks' },
            { text: 'Custom IoC Integration', link: '/configuration/ioc' },
          ]
        },
        {
          text: 'Document Database',
          collapsed: true,
          items: [
            { text: 'Marten as Document DB', link: '/documents/' },
            { text: 'Document Identity', link: '/documents/identity' },
            { text: 'Database Storage', link: '/documents/storage' },
            { text: 'Marten Metadata', link: '/documents/metadata' },
            { text: 'Opening Sessions', link: '/documents/sessions' },
            { text: 'Storing Documents', link: '/documents/storing' },
            { text: 'Deleting Documents', link: '/documents/deletes' },
            { text: 'Binary Documents', link: '/documents/binary-documents' },
            { text: 'PostgreSQL Sequences', link: '/documents/sequences' },
            {
              text: 'Querying Documents', link: '/documents/querying/', collapsed: true, items: [
                { text: 'Loading Documents by Id', link: '/documents/querying/byid' },
                { text: 'Checking Document Existence', link: '/documents/querying/check-exists' },
                { text: 'Querying Documents with Linq', link: '/documents/querying/linq/' },
                { text: 'Supported Linq Operators', link: '/documents/querying/linq/operators' },
                { text: 'Querying within Child Collections', link: '/documents/querying/linq/child-collections' },
                { text: 'Querying including Related Documents', link: '/documents/querying/linq/include' },
                { text: 'Joining Documents with GroupJoin', link: '/documents/querying/linq/group-join' },
                { text: 'Querying to IAsyncEnumerable', link: '/documents/querying/linq/async-enumerable' },
                { text: 'Extending Marten\'s Linq Support', link: '/documents/querying/linq/extending' },
                { text: 'Searching on String Fields', link: '/documents/querying/linq/strings' },
                { text: 'Projection Operators', link: '/documents/querying/linq/projections' },
                { text: 'Paging', link: '/documents/querying/linq/paging' },
                { text: 'Mixing Raw SQL with Linq', link: '/documents/querying/linq/sql' },
                { text: 'Searching with Boolean Flags', link: '/documents/querying/linq/booleans' },
                { text: 'Searching for NULL Values', link: '/documents/querying/linq/nulls' },
                { text: 'Querying C# Union Members', link: '/documents/querying/linq/unions' },
                { text: 'Querying with Postgres SQL', link: '/documents/querying/sql' },
                { text: 'Advanced Querying with Postgres SQL', link: '/documents/querying/advanced-sql' },
                { text: 'Querying for Raw JSON', link: '/documents/querying/query-json' },
                { text: 'Compiled Queries and Reusable Query Plans', link: '/documents/querying/compiled-queries' },
                { text: 'Batched Queries', link: '/documents/querying/batched-queries' },]
            },

            {
              text: 'Indexing Documents', link: '/documents/indexing/', collapsed: true, items: [
                { text: 'Calculated Indexes', link: '/documents/indexing/computed-indexes' },
                { text: 'Duplicated Fields', link: '/documents/indexing/duplicated-fields' },
                { text: 'Unique Indexes', link: '/documents/indexing/unique' },
                { text: 'Foreign Keys', link: '/documents/indexing/foreign-keys' },
                { text: 'GIN or GiST Indexes', link: '/documents/indexing/gin-gist-indexes' },
                { text: 'Metadata Indexes', link: '/documents/indexing/metadata-indexes' },
                { text: 'Ignore Indexes', link: '/documents/indexing/ignore-indexes' },]
            },


            { text: 'Execute custom SQL in session', link: '/documents/execute-custom-sql' },
            { text: 'Document Type Hierarchies', link: '/documents/hierarchies' },
            { text: 'Initial Baseline Data', link: '/documents/initial-data' },
            { text: 'Optimistic Concurrency', link: '/documents/concurrency' },
            { text: 'Full Text Searching', link: '/documents/full-text' },
            { text: 'PostGIS Spatial Support', link: '/documents/postgis' },
            { text: 'pgvector Support', link: '/documents/pgvector' },
            { text: 'TimescaleDB Support', link: '/documents/timescaledb' },
            { text: 'Noda Time Support', link: '/documents/noda-time' },
            { text: 'Partial updates/patching', link: '/documents/partial-updates-patching' },
            { text: 'AspNetCore Support', link: '/documents/aspnetcore' },
          ]
        },
        {
          text: 'Event Store',
          collapsed: true,
          items: [
            { text: 'Understanding Event Sourcing', link: '/events/learning' },
            { text: 'Marten as Event Store', link: '/events/' },
            { text: 'Quick Start', link: '/events/quickstart' },
            { text: 'Configuration', link: '/events/configuration' },
            { text: 'Storage', link: '/events/storage' },
            { text: 'Appending Events', link: '/events/appending' },
            { text: 'Bulk Appending Events', link: '/events/bulk-appending' },
            { text: 'Querying Events', link: '/events/querying' },
            { text: 'Metadata', link: '/events/metadata' },
            { text: 'Natural Keys', link: '/events/natural-keys' },
            { text: 'Dynamic Consistency Boundary', link: '/events/dcb' },
            { text: 'Optimizing Performance', link: '/events/optimizing' },
            { text: 'Binary Event Serialization', link: '/events/binary-serialization' },

            {
              text: 'Projections Overview', link: '/events/projections/', collapsed: true, items: [
                {
                  text: 'Aggregate Projections', link: '/events/projections/aggregate-projections', collapsed: true, items: [
                    { text: 'Using Conventional Methods', link: '/events/projections/conventions' },
                    { text: 'Using Explicit Code', link: '/events/projections/explicit' },
                    { text: 'Single Stream Projections and Snapshots', link: '/events/projections/single-stream-projections' },
                    { text: 'Using Event Metadata', link: '/events/projections/using-metadata' },
                    { text: 'Enriching Events', link: '/events/projections/enrichment' },
                    { text: 'Side Effects', link: '/events/projections/side-effects' },
                  ]
                },
                {
                  text: 'Multi-Stream Projections', link: '/events/projections/multi-stream-projections', collapsed: true, items: [
                    { text: 'Recipes', link: '/events/projections/multi-stream-recipes' },
                    { text: 'Projecting by Event Type', link: '/events/projections/projection-by-event-type' },
                    { text: 'Grouping by Tags', link: '/events/projections/grouping-by-tags' },
                    { text: 'Single Tag Projections', link: '/events/projections/single-tag-projections' },
                    { text: 'Custom Grouping', link: '/events/projections/custom-grouping' },
                    { text: 'Fanning Out Events', link: '/events/projections/fan-out' },
                  ]
                },
                {
                  text: 'Other Projection Types', collapsed: true, items: [
                    { text: 'Event Projections', link: '/events/projections/event-projections' },
                    { text: 'Flat Table Projections', link: '/events/projections/flat' },
                    { text: 'EF Core Projections', link: '/events/projections/efcore' },
                    { text: 'Composite or Chained Projections', link: '/events/projections/composite' },
                    { text: 'Custom Projections', link: '/events/projections/custom' },
                  ]
                },
                {
                  text: 'Reading Projected Data', collapsed: true, items: [
                    { text: 'Reading Aggregates', link: '/events/projections/read-aggregates' },
                    { text: 'Live Aggregations', link: '/events/projections/live-aggregates' },
                    { text: 'ProjectLatest — Include Pending Events', link: '/events/projections/project-latest' },
                  ]
                },
                {
                  text: 'Running and Testing', collapsed: true, items: [
                    { text: 'Inline Projections', link: '/events/projections/inline' },
                    { text: 'Testing Projections', link: '/events/projections/testing' },
                    { text: 'Rebuilding Projections', link: '/events/projections/rebuilding' },
                    { text: 'Rebuilding by Identity', link: '/events/projections/rebuilding-by-identity' },
                    { text: 'Projection Switchover', link: '/events/projections/switchover' },
                    { text: 'Several Shards for One Projection', link: '/events/projections/shards' },
                    { text: 'Tracking Projection Definitions', link: '/events/projections/definitions' },
                    { text: 'Projections and IoC Services', link: '/events/projections/ioc' },
                    { text: 'Ancillary Stores in Projections', link: '/events/projections/ancillary-stores' },
                    { text: 'Projections with F#', link: '/events/projections/fsharp' },
                  ]
                },
              ]
            },
            {
              text: 'Async Daemon', link: '/events/async-daemon/', collapsed: true, items: [
                { text: 'Sequence Gaps and Late Events', link: '/events/async-daemon/high-water-mark' },
                { text: 'Error Handling and Parked Identities', link: '/events/async-daemon/errors' },
                { text: 'Tuning the Daemon', link: '/events/async-daemon/tuning' },
                { text: 'Operating the Daemon', link: '/events/async-daemon/operations' },
                { text: 'Monitoring the Daemon', link: '/events/async-daemon/monitoring' },
                { text: 'Health Checks', link: '/events/async-daemon/healthchecks' },
                { text: 'Reading Async Projection Data', link: '/events/async-daemon/reading-async-data' },]
            },
            {
              text: 'Event Subscriptions',
              link: '/events/subscriptions'
            },
            {
              text: 'Event Versioning',
              link: '/events/versioning'
            },
            {
              text: 'Managing Stored Events', link: '/events/managing-events', collapsed: true, items: [
                { text: 'Archiving Streams', link: '/events/archiving' },
                { text: 'Partitioning Archived Events', link: '/events/archive-partitioning' },
                { text: 'Stream Compacting', link: '/events/compacting' },
                { text: 'Shrinking mt_events', link: '/events/shrinking' },
                { text: 'Deleting Streams', link: '/events/deleting-streams' },
                { text: 'Marking Events as Skipped', link: '/events/skipping' },
                { text: 'Rewriting Stored Events', link: '/events/rewriting' },
                { text: 'Copying and Transforming a Stream', link: '/events/copy-and-transform-stream' },
                { text: 'Removing Protected Information', link: '/events/protection' },]
            },
            {
              text: 'Aggregates, events and repositories',
              link: '/scenarios/aggregates-events-repositories'
            },
          ]
        },
        {
          text: 'Multi-Tenancy',
          collapsed: true,
          items: [
            { text: 'Choosing a Strategy', link: '/multi-tenancy/' },
            { text: 'Multi-Tenanted Documents', link: '/multi-tenancy/documents' },
            { text: 'Partitioning Document Tables', link: '/multi-tenancy/partitioning' },
            { text: 'Row Level Security', link: '/multi-tenancy/row-level-security' },
            { text: 'Multi-Tenanted Events', link: '/multi-tenancy/events' },
            { text: 'Per-Tenant Event Partitioning', link: '/multi-tenancy/event-partitioning' },
            { text: 'Database per Tenant', link: '/multi-tenancy/database-per-tenant' },
            { text: 'Sharded Database Pool', link: '/multi-tenancy/sharded' },
            { text: 'Working with Many Databases', link: '/multi-tenancy/managing-databases' },
          ]
        },
        {
          text: 'Tutorials',
          collapsed: true,
          items: [
            { text: 'Building a Freight & Delivery System', link: '/tutorials/' },
            { text: 'Getting Started', link: '/tutorials/getting-started' },
            { text: 'Modeling documents', link: '/tutorials/modeling-documents' },
            { text: 'Evolve to event sourcing', link: '/tutorials/evolve-to-event-sourcing' },
            { text: 'Event-Sourced Aggregate', link: '/tutorials/event-sourced-aggregate' },
            { text: 'Read model projections', link: '/tutorials/read-model-projections' },
            { text: 'Cross-Aggregate Views', link: '/tutorials/cross-aggregate-views' },
            { text: 'Distributed systems with Wolverine', link: '/tutorials/wolverine-integration' },
            { text: 'Advanced Considerations', link: '/tutorials/advanced-considerations' },
            { text: 'Conclusion', link: '/tutorials/conclusion' }
          ]
        },
        {
          text: 'Testing',
          collapsed: true,
          items: [
            { text: 'Integration Testing', link: '/testing/integration' },
            { text: 'Unit Testing Event Handlers', link: '/testing/unit-testing-event-handlers' },
          ]
        },
        {
          text: 'DevOps',
          collapsed: true,
          items: [
            { text: 'DevOps', link: '/devops/devops' },
          ]
        },
        {
          text: 'Diagnostics',
          collapsed: true,
          items: [
            { text: 'Diagnostics and Instrumentation', link: '/diagnostics' },
            { text: 'Open Telemetry and Metrics', link: '/otel' },
          ]
        },
        {
          text: 'Schema',
          collapsed: true,
          items: [
            { text: 'Database Management', link: '/schema/' },
            { text: 'Schema Migrations', link: '/schema/migrations' },
            { text: 'Exporting Schema Definition', link: '/schema/exporting' },
            { text: 'Customizing Schema Generation', link: '/schema/authorization' },
            { text: 'Schema Feature Extensions', link: '/schema/extensions' },
            { text: 'Tearing Down Document Storage', link: '/schema/cleaning' },
          ]
        },
        {
          text: 'Troubleshoot',
          collapsed: true,
          items: [
            { text: 'FAQ & Troubleshooting', link: '/troubleshoot' }
          ]
        },
        {
          text: 'Error Reference',
          collapsed: true,
          items: [
            { text: 'Overview', link: '/errors/' },
            { text: 'BadLinqExpressionException', link: '/errors/bad-linq-expression-exception' },
            { text: 'MartenCommandException', link: '/errors/marten-command-exception' },
            { text: 'ConcurrentUpdateException', link: '/errors/concurrent-update-exception' },
            { text: 'SessionTransactionUnusableException', link: '/errors/session-transaction-unusable-exception' },
            { text: 'MartenSchemaException', link: '/errors/marten-schema-exception' },
            { text: 'DocumentIdTypeMismatchException', link: '/errors/document-id-type-mismatch-exception' },
            { text: 'InvalidCompiledQueryException', link: '/errors/invalid-compiled-query-exception' },
            { text: 'AmbiguousFullTextIndexException', link: '/errors/ambiguous-full-text-index-exception' },
            { text: 'DefaultTenantUsageDisabledException', link: '/errors/default-tenant-usage-disabled-exception' },
            { text: 'InvalidStreamOperationException', link: '/errors/invalid-stream-operation-exception' },
            { text: 'StreamTypeMissingException', link: '/errors/stream-type-missing-exception' }
          ]
        },
        {
          text: 'Scenarios',
          collapsed: true,
          items: [
            {
              text: 'Aggregates, events and repositories',
              link: '/scenarios/aggregates-events-repositories'
            },
            {
              text: 'Dynamic data',
              link: '/scenarios/dynamic-data'
            },
            {
              text: 'Using sequences for unique identifiers',
              link: '/scenarios/using-sequence-for-unique-id'
            },
            {
              text: 'Command Handler Workflow for Capturing Events',
              link: '/scenarios/command_handler_workflow'
            }
          ]
        },
        {
          text: 'Community',
          collapsed: true,
          items: [
            {
              text: 'Tools and Libraries',
              link: '/community/tools-and-libraries'
            },
          ]
        },
      ]
    }
  },
  markdown: {
    config: (md) => {
      md.use(blockEmbedPlugin)
    }
  },
  vite: {
    plugins: [llmstxt(), freightShippingTutorialZipPlugin()]
  }
}

export default defineConfig(withMermaid(config))
