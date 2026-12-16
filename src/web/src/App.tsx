import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { MotionConfig } from 'framer-motion'
import { useState, type ReactNode } from 'react'
import { BrowserRouter, Navigate, Route, Routes } from 'react-router'
import { AgentDetailPage } from '@/agents/AgentDetailPage'
import { AgentsPage } from '@/agents/AgentsPage'
import { DatabasesPage } from '@/databases/DatabasesPage'
import { IntegrityPage } from '@/integrity/IntegrityPage'
import { JobsPage } from '@/jobs/JobsPage'
import { JobDetailPage } from '@/snapshots/JobDetailPage'
import { RunsPage } from '@/runs/RunsPage'
import { DestinationsPage } from '@/destinations/DestinationsPage'
import { RedirectIfSignedIn, RequireAuth, RequireEnrollment, SessionExpiredWatcher } from '@/auth/guards'
import { BrandProvider } from '@/brand/BrandProvider'
import { AppLayout } from '@/components/layout/AppLayout'
import { AuditPage } from '@/pages/AuditPage'
import { DashboardPage } from '@/dashboard/DashboardPage'
import { BrandAdminPage } from '@/pages/admin/BrandAdminPage'
import { EmailAdminPage } from '@/pages/admin/EmailAdminPage'
import { UpdatesPage } from '@/updates/UpdatesPage'
import { UsersPage } from '@/users/UsersPage'
import { ConfigurationPage } from '@/configuration/ConfigurationPage'
import { TemplatesPage } from '@/templates/TemplatesPage'
import { NotificationsPage } from '@/notifications/NotificationsPage'
import { ActivationPage } from '@/pages/auth/ActivationPage'
import { EnrollmentPage } from '@/pages/auth/EnrollmentPage'
import { LoginPage } from '@/pages/auth/LoginPage'
import { SecondFactorPage } from '@/pages/auth/SecondFactorPage'
import { DesignSystemDemoPage } from '@/pages/DesignSystemDemoPage'
import { NotFoundPage } from '@/pages/NotFoundPage'
import { SettingsPage } from '@/pages/SettingsPage'
import { SetupPage } from '@/pages/setup/SetupPage'
import { ThemeProvider } from '@/theme/ThemeProvider'

export function AppProviders({ children, client }: { children: ReactNode; client?: QueryClient }) {
  const [queryClient] = useState(() => client ?? new QueryClient())
  return (
    <QueryClientProvider client={queryClient}>
      <BrandProvider>
        <ThemeProvider>
          {/* Honors prefers-reduced-motion for every framer-motion animation. */}
          <MotionConfig reducedMotion="user">{children}</MotionConfig>
        </ThemeProvider>
      </BrandProvider>
    </QueryClientProvider>
  )
}

/**
 * Routes. Public: the sign-in screens (and, in 1d-2, setup). Everything else sits under RequireAuth, which wants a
 * session with its second factor verified; the server enforces the same rule on every endpoint.
 */
export function AppRoutes() {
  return (
    <>
      <SessionExpiredWatcher />
      <Routes>
        <Route
          path="/login"
          element={
            <RedirectIfSignedIn>
              <LoginPage />
            </RedirectIfSignedIn>
          }
        />
        <Route
          path="/login/2fa"
          element={
            <RedirectIfSignedIn>
              <SecondFactorPage method="totp" />
            </RedirectIfSignedIn>
          }
        />
        <Route
          path="/login/recovery"
          element={
            <RedirectIfSignedIn>
              <SecondFactorPage method="recovery" />
            </RedirectIfSignedIn>
          }
        />
        <Route path="/setup" element={<SetupPage />} />
        <Route path="/activate" element={<ActivationPage />} />
        <Route
          path="/enroll"
          element={
            <RequireEnrollment>
              <EnrollmentPage />
            </RequireEnrollment>
          }
        />
        <Route element={<RequireAuth />}>
          <Route element={<AppLayout />}>
            <Route index element={<DashboardPage />} />
            <Route path="agents" element={<AgentsPage />} />
            <Route path="agents/:id" element={<AgentDetailPage />} />
            <Route path="jobs" element={<JobsPage />} />
            <Route path="jobs/:id" element={<JobDetailPage />} />
            <Route path="databases" element={<DatabasesPage />} />
            <Route path="runs" element={<RunsPage />} />
            <Route path="destinations" element={<DestinationsPage />} />
            <Route path="integrity" element={<IntegrityPage />} />
            <Route path="audit" element={<AuditPage />} />
            <Route path="notifications" element={<NotificationsPage />} />
            <Route path="settings" element={<SettingsPage />} />
            <Route path="admin" element={<Navigate to="/settings" replace />} />
            <Route path="admin/brand" element={<BrandAdminPage />} />
            <Route path="admin/email" element={<EmailAdminPage />} />
            <Route path="admin/templates" element={<TemplatesPage />} />
            <Route path="admin/configuration" element={<ConfigurationPage />} />
            <Route path="admin/updates" element={<UpdatesPage />} />
            <Route path="admin/users" element={<UsersPage />} />
            {import.meta.env.DEV && <Route path="design" element={<DesignSystemDemoPage />} />}
            <Route path="*" element={<NotFoundPage />} />
          </Route>
        </Route>
      </Routes>
    </>
  )
}

export function App() {
  return (
    <AppProviders>
      <BrowserRouter>
        <AppRoutes />
      </BrowserRouter>
    </AppProviders>
  )
}
