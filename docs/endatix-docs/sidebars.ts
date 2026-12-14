import type { SidebarsConfig } from "@docusaurus/plugin-content-docs";

/**
 * Master Switch: Developers | End Users.
 * Building Your Solution and Configuration use explicit categories so the root index
 * is only at parent level (no duplicate) and subcategories (Authentication, Authorization,
 * Deployment; Settings) keep their third-level hierarchy.
 */
const sidebars: SidebarsConfig = {
  devSidebar: [
    {
      type: "category",
      label: "Getting Started",
      collapsed: false,
      link: {
        type: "generated-index",
        slug: "getting-started",
        title: "Getting Started",
      },
      items: [
        "getting-started/quick-start",
        "getting-started/system-requirements",
        "getting-started/setup-nuget-package",
        "getting-started/setup-repository",
        "getting-started/what-is-endatix",
        "getting-started/architecture",
      ],
    },
    {
      type: "category",
      label: "Guides",
      collapsed: true,
      link: { type: "generated-index", slug: "guides", title: "Guides" },
      items: [
        "guides/webhooks",
        "guides/embed-form-via-iframe",
        "guides/session-bridge",
        "guides/customize-exports",
        "guides/collecting-submitters-data",
        "guides/external-authorization",
        "guides/api-permissions-reference",
        "guides/form-prefilling",
        "guides/json-to-jsonb-migration",
        {
          type: "category",
          label: "Upgrading",
          collapsed: true,
          link: { type: "doc", id: "guides/upgrading/index" },
          items: ["guides/upgrading/v0-9-5", "guides/upgrading/v0-9-4", "guides/upgrading/v0-9-3", "guides/upgrading/v0-9-2", "guides/upgrading/v0-9-1"],
        },
      ],
    },
    {
      type: "category",
      label: "Building Your Solution",
      collapsed: true,
      link: { type: "doc", id: "building-your-solution/index" },
      items: [
        {
          type: "category",
          label: "Authentication",
          link: {
            type: "doc",
            id: "building-your-solution/authentication/index",
          },
          collapsed: true,
          items: [
            "building-your-solution/authentication/endatix-jwt",
            "building-your-solution/authentication/google-oauth",
            "building-your-solution/authentication/keycloak",
          ],
        },
        {
          type: "category",
          label: "Authorization",
          link: {
            type: "doc",
            id: "building-your-solution/authorization/index",
          },
          collapsed: true,
          items: [
            "building-your-solution/authorization/keycloak-rbac",
            "building-your-solution/authorization/respondent-access-denial",
          ],
        },
        {
          type: "category",
          label: "Deployment",
          collapsed: true,
          items: [
            "building-your-solution/deployment/self-hosting",
            "building-your-solution/deployment/azure",
            "building-your-solution/deployment/subfolder-deployment",
            "building-your-solution/deployment/reverse-proxy-deployment",
          ],
        },
      ],
    },
    {
      type: "category",
      label: "Configuration",
      collapsed: true,
      link: { type: "doc", id: "configuration/index" },
      items: [
        "configuration/api-configuration",
        "configuration/asset-storage",
        "configuration/data-configuration",
        "configuration/background-processing",
        "configuration/infrastructure-configuration",
        "configuration/security-configuration",
        "configuration/observability",
        "configuration/bring-your-own-telemetry",
        "configuration/brand-pack",
        {
          type: "category",
          label: "Settings",
          link: { type: "doc", id: "configuration/settings/index" },
          collapsed: true,
          items: [
            "configuration/settings/auth-settings",
            "configuration/settings/cors-settings",
            "configuration/settings/data-settings",
            "configuration/settings/email-settings",
            "configuration/settings/health-checks",
            "configuration/settings/hub-settings",
            "configuration/settings/persistence-settings",
            "configuration/settings/storage-settings",
          ],
        },
      ],
    },
    {
      type: "html",
      value: "PRODUCTS",
      className: "sidebar-products-divider",
    },
    {
      type: "category",
      label: "Endatix API",
      collapsed: false,
      items: [
        "developers/api/index",
        "developers/api/email-providers",
        "developers/api/health-checks",
        "developers/api/feature-flags",
        "developers/api/required-actions",
        "developers/api/data-lists-translations",
        "developers/api/audience",
        "developers/api/special-answers-in-exports",
        "developers/integration-testing",
        {
          type: "link",
          label: "API Reference",
          href: "/docs/developers/api/api-reference",
        },
      ],
    },
    {
      type: "category",
      label: "Endatix Hub",
      collapsed: false,
      items: [
        "developers/hub/index",
        "developers/hub/environment",
        "developers/hub/observability",
        "developers/hub/embed-events",
        "developers/hub/azure-storage",
        "developers/hub/rustfs-storage",
        "developers/hub/maintenance-mode",
      ],
    },
  ],
  userSidebar: [
    "end-users/index",
    {
      type: "category",
      label: "Guides",
      collapsed: false,
      items: [
        "end-users/guides/start-your-first-survey",
        "end-users/guides/run-a-personalized-survey",
      ],
    },
    {
      type: "category",
      label: "Forms",
      collapsed: false,
      link: {
        type: "generated-index",
        slug: "end-users/forms",
        title: "Forms",
      },
      items: [
        {
          type: "category",
          label: "Form Builder",
          collapsed: false,
          link: {
            type: "generated-index",
            slug: "end-users/forms/form-builder",
            title: "Form Builder",
          },
          items: [
            "end-users/forms/form-builder/form-display-modes",
            "end-users/forms/form-builder/form-navigation",
            "end-users/forms/form-builder/survey-logo",
            "end-users/forms/form-builder/question-settings",
            "end-users/forms/form-builder/thank-you-page",
            "end-users/forms/form-builder/conditional-logic",
            "end-users/forms/form-builder/logic-expressions",
            "end-users/forms/form-builder/custom-variables",
            "end-users/forms/form-builder/triggers",
            "end-users/forms/form-builder/validation",
            "end-users/forms/form-builder/panels",
            "end-users/forms/form-builder/question-loops",
            "end-users/forms/form-builder/randomization-of-choices",
            "end-users/forms/form-builder/blind-search",
            "end-users/forms/form-builder/carry-forward",
            "end-users/forms/form-builder/text-piping",
            "end-users/forms/form-builder/rich-text-formatting",
            {
              type: "category",
              label: "Question Types",
              collapsed: false,
              link: {
                type: "generated-index",
                slug: "end-users/forms/form-builder/question-types",
                title: "Question Types",
                description:
                  "The question types available in the Form Builder, and the settings each one supports.",
              },
              items: [
                "end-users/forms/form-builder/question-types/text-questions",
                "end-users/forms/form-builder/question-types/choice-questions",
                "end-users/forms/form-builder/question-types/rating-and-ranking-questions",
                "end-users/forms/form-builder/question-types/matrix-questions",
                "end-users/forms/form-builder/question-types/file-upload-question",
                "end-users/forms/form-builder/question-types/display-and-calculated-widgets",
              ],
            },
          ],
        },
        {
          type: "category",
          label: "Translation and Localization",
          collapsed: false,
          link: {
            type: "doc",
            id: "end-users/forms/translation-and-localization/index",
          },
          items: [
            "end-users/forms/translation-and-localization/form-translation",
            "end-users/forms/translation-and-localization/ai-translation",
            "end-users/forms/translation-and-localization/excel-import",
          ],
        },
        {
          type: "category",
          label: "Form Settings",
          collapsed: false,
          link: {
            type: "generated-index",
            slug: "end-users/forms/form-settings",
            title: "Form Settings",
            description:
              "Workspace and per-form settings that control how forms behave for respondents.",
          },
          items: ["end-users/forms/submission-expiration"],
        },
        "end-users/forms/prefilling-and-personalization",
        "end-users/forms/audience",
        "end-users/forms/personalized-forms",
        "end-users/forms/exporting-importing-forms",
      ],
    },
    "end-users/data-lists/index",
    {
      type: "category",
      label: "Sharing and Embedding",
      collapsed: false,
      link: {
        type: "generated-index",
        slug: "end-users/sharing",
        title: "Sharing and Embedding",
        description:
          "Get a form in front of respondents: who can open it, and how the link reaches them.",
      },
      items: [
        "end-users/sharing/public-and-private-forms",
        "end-users/sharing/embedding",
        "end-users/sharing/single-submission",
      ],
    },
    {
      type: "category",
      label: "Submissions",
      collapsed: false,
      link: {
        type: "generated-index",
        slug: "end-users/submissions",
        title: "Submissions",
        description:
          "Review, filter, and manage the responses collected by your forms.",
      },
      items: [
        "end-users/submissions/viewing-submissions",
        "end-users/submissions/testing-submissions",
        "end-users/submissions/submission-details",
        "end-users/submissions/sharing-submissions",
        "end-users/submissions/exporting-submissions",
      ],
    },
    {
      type: "category",
      label: "Administration",
      collapsed: false,
      link: {
        type: "generated-index",
        slug: "administration",
        title: "Administration",
      },
      items: [
        "end-users/administration/platform-admins",
        "end-users/administration/users/index",
        "end-users/administration/auth-settings",
        "end-users/administration/email-settings",
        "end-users/administration/environment",
      ],
    },
  ],
};

export default sidebars;
