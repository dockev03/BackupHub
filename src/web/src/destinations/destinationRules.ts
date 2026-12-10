/** Same limits as the server (`Destination.cs`), so a typo is caught before the round trip. */
export const limits = { name: 64, rootFolder: 128, credential: 256 } as const

export const defaultRootFolder = 'BackupHub'

const hasWhiteSpace = (value: string) => /\s/.test(value)

export interface FormValues {
  name: string
  rootFolder: string
  clientId: string
  clientSecret: string
}

/** Field problems as i18n keys under `destinations.errors`, or none. */
type FieldError = 'name' | 'rootFolder' | 'credential'

export function validate(values: FormValues): Partial<Record<keyof FormValues, FieldError>> {
  const errors: Partial<Record<keyof FormValues, FieldError>> = {}
  const name = values.name.trim()
  if (name === '' || name.length > limits.name) errors.name = 'name'
  if (values.rootFolder.trim().length > limits.rootFolder) errors.rootFolder = 'rootFolder'
  for (const field of ['clientId', 'clientSecret'] as const) {
    const value = values[field].trim()
    if (value === '' || value.length > limits.credential || hasWhiteSpace(value)) errors[field] = 'credential'
  }
  return errors
}
