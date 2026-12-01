# Website

This website is built using [Docusaurus](https://docusaurus.io/), a modern static website generator.

> [!TIP]
> To learn more how to add pages and manage the content with it, check this [5 minutes guide](https://docusaurus.io/docs)

### Prerequisites

* Node.js 22 (non-EOL LTS — see [Node.js EOL](https://nodejs.org/en/about/eol))
* pnpm package manager

### Installation

```
$ pnpm install
```

### Local Development

```
$ pnpm start
```

This command starts a local development server and opens up a browser window. Most changes are reflected live without having to restart the server. Site should run on [http://localhost:3005](http://localhost:3005/)

### Build

```
$ pnpm build
```

This command generates static content into the `build` directory and can be served using any static contents hosting service.

### Deployment

A push to `main` that touches this folder deploys the site to the Endatix Hetzner cluster. `.github/workflows/publish-docs-image.yml` builds `ghcr.io/endatix/endatix-docs:<commit SHA>`: nginx serving `build/` as a non-root user on port 8080 (`docker/Dockerfile`). It also packages the Helm chart in `helm/endatix-docs` as `0.0.0-g<commit SHA>`, with the SHA as appVersion and so as the image tag it deploys, pushes it to `oci://ghcr.io/endatix/charts`, and asks `endatix-infra` to pin that chart version. ArgoCD rolls it out on the Hetzner cluster; the cluster's values set the hostname, HSTS and `noindex`. `docker/nginx.conf` holds the redirects, the no-trailing-slash rule, the 404 page, headers and the `.json` MIME type. HSTS comes from the cluster's Ingress. On `main` the workflow then submits the changed URLs to IndexNow.

To check the image locally:

```
$ pnpm build
$ docker build -f docker/Dockerfile -t endatix-docs .
$ docker run --rm --read-only --tmpfs /tmp -p 8080:8080 endatix-docs
```
