import { api } from '../api/client';

export interface User {
  id: string;
  email: string;
  role: 'admin' | 'auditor' | 'member';
  totpEnabled: boolean;
  disabledAt: string | null;
  createdAt: string;
}

export const usersKey = ['users'] as const;

export const fetchUsers = () => api.get<User[]>('/users');
