---
description: "Supported versions of Marten, .NET and PostgreSQL."
---

# Support Policy

Community support (via our Github & Discord) is offered for the current major version of Marten. The previous major version is supported for high-priority bug and security patches for up to 6 months after a new major version is released.

Customers with a [JasperFx Support Plan](https://jasperfx.net/support-plans/) are granted priority for questions, feature requests and bug fixes. Support for previous versions of Marten is also available under these plans.

| Marten Version | End-of-Life |    Status     |  Support Options   |
| -------------- | :---------: | :-----------: | :----------------: |
| 10             |   Current   |    Current    | Community/JasperFx |
| 9              |  Jun 2027   | P1 Fixes Only | Community/JasperFx |
| 8              |  Nov 2026   |      EoL      | Community/JasperFx |
| 7              |  Dec 2025   |      EoL      | Community/JasperFx |
| 6              |  Sep 2024   |      EoL      |      JasperFx      |
| 5              |  Nov 2023   |      EoL      |      JasperFx      |
| 4              |  Sep 2022   |      EoL      |      JasperFx      |
| 3              |  May 2021   |      EoL      |      JasperFx      |

## .NET Version Compatibility

Marten aligns with the [.NET Support Lifecycle](https://dotnet.microsoft.com/platform/support/policy/dotnet-core) to determine platform support. Marten 10 targets `net10.0` and `net11.0`.

| Marten Version |      .NET 5      |      .NET 6      |      .NET 7      |      .NET 8      |      .NET 9      |     .NET 10      |     .NET 11      |
| -------------- |:----------------:|:----------------:|:----------------:|:----------------:|:----------------:|:----------------:|:----------------:|
| 10             |       :x:        |       :x:        |       :x:        |       :x:        |       :x:        |:white_check_mark:|:white_check_mark:|
| 9              |       :x:        |       :x:        |       :x:        |       :x:        |:white_check_mark:|:white_check_mark:|       :x:        |
| 8              |       :x:        |       :x:        |       :x:        |:white_check_mark:|:white_check_mark:|:white_check_mark:|       :x:        |
| 7              |       :x:        |:white_check_mark:|:white_check_mark:|:white_check_mark:|:white_check_mark:|       :x:        |       :x:        |
| 6              |       :x:        |:white_check_mark:|:white_check_mark:|       :x:        |       :x:        |       :x:        |       :x:        |
| 5              |:white_check_mark:|:white_check_mark:|       :x:        |       :x:        |       :x:        |       :x:        |       :x:        |
| 4              |:white_check_mark:|:white_check_mark:|       :x:        |       :x:        |       :x:        |       :x:        |       :x:        |

## Postgres Version Compatibility

Marten aligns with the [PostgreSQL Support Lifecycle](https://www.postgresql.org/support/versioning/) to determine platform support. Marten currently targets versions 14 and onwards, but our continuous integration
builds run against PostgreSQL 15 and the latest PostgreSQL release. We recommend at least version 15, as Marten might require more recent JSONB features in future releases.
