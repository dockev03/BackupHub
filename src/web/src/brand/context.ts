import { createContext } from 'react'
import type { Brand } from './brand'
import { defaultBrand } from './defaultBrand'

export const BrandContext = createContext<Brand>(defaultBrand)
